// Стенд главы 11 «Модель памяти: volatile, Interlocked и lock-free».
//
// Что здесь проверяется: только то, что воспроизводится детерминированно —
// потеря обновлений у обычного ++, корректность Interlocked, lock и CAS-цикла.
// Видимость и переупорядочивание детерминированно НЕ воспроизводятся: документация
// прямо называет поведение без volatile недетерминированным, поэтому в главе они
// даны цитатами, а здесь печатается наблюдение (может отличаться от запуска к запуску).
using System.Diagnostics;
using System.Runtime.InteropServices;

// Счётчик расхождений: в конце процесс завершится кодом 1, если что-то не сошлось
var failures = 0;

// Печать одной проверки: имя, совпало ли ожидание, что получилось
void Check(string name, bool ok, string details)
{
    Console.WriteLine((ok ? "ok    " : "ПРОВАЛ") + " | " + name + " | " + details);
    if (!ok) failures++;
}

// Печать наблюдения: не влияет на код возврата, потому что результат зависит от машины
void Info(string name, string details) => Console.WriteLine("info  | " + name + " | " + details);

// Сколько потоков бьют по одному счётчику и сколько раз каждый
const int Writers = 8;
const int PerWriter = 200_000;
const int Expected = Writers * PerWriter;   // столько должно получиться при атомарном счёте

// Запуск одной и той же работы в N потоках и ожидание их завершения
void RunThreads(Action body)
{
    var threads = new Thread[Writers];                       // массив потоков: ровно Writers штук
    for (var i = 0; i < Writers; i++)                        // создаём каждый поток отдельно
    {
        threads[i] = new Thread(() => body());                // поток выполняет переданную работу
        threads[i].Start();                                   // старт: поток уходит в планировщик
    }
    foreach (var t in threads) t.Join();                       // ждём завершения всех до одной проверки
}

Console.WriteLine($"ОС: {RuntimeInformation.OSArchitecture}, процесс: {RuntimeInformation.ProcessArchitecture}, "
    + $"рантайм: {RuntimeInformation.FrameworkDescription}, ядер: {Environment.ProcessorCount}");
Console.WriteLine($"потоков: {Writers}, инкрементов на поток: {PerWriter}, ожидаемый итог: {Expected}");
Console.WriteLine();

// ---------- 1. Обычный ++ : чтение, сложение и запись — три отдельных шага ----------
Console.WriteLine("== 1. `counter++` из нескольких потоков ==");
var plain = 0;                                                // обычное поле, без синхронизации
RunThreads(() =>                                             // восемь потоков одновременно
{
    for (var i = 0; i < PerWriter; i++) plain++;              // «прочитать, прибавить, записать»
});
Info("счётчик без синхронизации", $"{plain} из {Expected} (потеряно {Expected - plain})");
Check("без синхронизации итог меньше ожидаемого", plain <= Expected, $"{plain} ≤ {Expected}");

// ---------- 2. Interlocked.Increment: атомарная операция ----------
Console.WriteLine("== 2. Interlocked.Increment ==");
var atomic = 0;                                              // тот же счётчик, но через Interlocked
RunThreads(() =>                                             // то же самое число потоков и итераций
{
    for (var i = 0; i < PerWriter; i++) Interlocked.Increment(ref atomic);   // атомарно: без потерь
});
Check("Interlocked.Increment не теряет обновления", atomic == Expected, $"{atomic} из {Expected}");

// ---------- 3. lock: взаимное исключение вокруг обычного ++ ----------
Console.WriteLine("== 3. lock вокруг ++ ==");
var locked = 0;                                              // счётчик под блокировкой
var gate = new object();                                     // объект-замок: должен быть один на всех
RunThreads(() =>                                             // те же потоки
{
    for (var i = 0; i < PerWriter; i++)                      // столько же итераций
    {
        lock (gate) locked++;                                // внутри lock в теле всегда один поток
    }
});
Check("lock не теряет обновления", locked == Expected, $"{locked} из {Expected}");

// ---------- 4. CAS-цикл: обновление «прочитать — сравнить — записать» ----------
Console.WriteLine("== 4. Interlocked.CompareExchange (CAS-цикл) ==");
var maxValue = 0;                                            // сюда потоки «проталкивают» максимум
RunThreads(() =>                                             // те же восемь потоков
{
    for (var i = 0; i < 50_000; i++)                         // каждый предлагает все значения 0..49 999
    {
        int seen;                                            // что лежало в поле в момент чтения
        do
        {
            seen = Volatile.Read(ref maxValue);              // читаем текущее значение поля
        }
        while (i > seen                                      // пока наше значение больше текущего
               && Interlocked.CompareExchange(ref maxValue, i, seen) != seen);  // меняем, если не изменилось
    }
});
Check("CAS-цикл находит максимум без блокировки", maxValue == 49_999, $"{maxValue}, ожидалось 49999");

// ---------- 5. Interlocked.Exchange: «захват» ровно одному потоку ----------
Console.WriteLine("== 5. Interlocked.Exchange как одноразовый флаг ==");
var captured = 0;                                            // сколько потоков увидели исходный 0
var flag = 0;                                                // 0 — свободно, 1 — занято навсегда
RunThreads(() =>
{
    if (Interlocked.Exchange(ref flag, 1) == 0)              // вернулось прежнее значение поля
    {
        Interlocked.Increment(ref captured);                 // фиксируем единственный успешный захват
    }
});
Check("Interlocked.Exchange пропускает ровно один поток", captured == 1, $"захватов: {captured}");

// ---------- 6. Наблюдение: цикл ожидания по обычному полю и по volatile ----------
Console.WriteLine("== 6. Наблюдение: цикл ожидания флага (результат зависит от машины) ==");
var plainFlag = new FlagHolder();                            // держатель обычного поля
var stopwatch = Stopwatch.StartNew();                        // замер времени ожидания
var writer = new Thread(() => { Thread.Sleep(50); plainFlag.SetPlain(); });   // писатель поставит флаг
writer.Start();                                              // старт писателя
var readLoopEnded = false;                                   // завершился ли цикл чтения
while (!plainFlag.ReadPlain())                               // чтение обычного поля в цикле
{
    if (stopwatch.ElapsedMilliseconds > 2000) break;         // страховка: не виснем в стенде навсегда
    Thread.SpinWait(50);                                     // короткая пауза, чтобы не жечь ядро вхолостую
}
readLoopEnded = plainFlag.ReadPlain();                       // после выхода проверяем, увидели ли флаг
writer.Join();                                               // ждём писателя
Info("цикл по обычному полю", readLoopEnded
    ? $"флаг увиден за {stopwatch.ElapsedMilliseconds} мс"
    : $"флаг не увиден за {stopwatch.ElapsedMilliseconds} мс (это и есть поднятое чтение)");

var volatileFlag = new FlagHolder();                         // второй держатель — с volatile
stopwatch.Restart();                                         // новый замер
var writer2 = new Thread(() => { Thread.Sleep(50); volatileFlag.SetVolatile(); });  // писатель с release
writer2.Start();                                             // старт второго писателя
while (!volatileFlag.ReadVolatile())                         // чтение с acquire-семантикой
{
    if (stopwatch.ElapsedMilliseconds > 2000) break;         // та же страховка
    Thread.SpinWait(50);                                     // та же пауза
}
writer2.Join();                                              // ждём писателя
Check("цикл по volatile-полю завершается", volatileFlag.ReadVolatile(),
    $"флаг увиден за {stopwatch.ElapsedMilliseconds} мс");

// Итог: сколько проверок не сошлось
Console.WriteLine();
Console.WriteLine(failures == 0 ? "Расхождений: 0" : $"Расхождений: {failures}");
return failures == 0 ? 0 : 1;

// Держатель флага: одно и то же поле читается и пишется двумя способами
internal sealed class FlagHolder
{
    private bool _flag;                                      // обычное поле: JIT вправе «поднять» чтение

    public bool ReadPlain() => _flag;                        // чтение без барьера памяти

    public bool ReadVolatile() => Volatile.Read(ref _flag);  // чтение с acquire-семантикой

    public void SetPlain() => _flag = true;                  // обычная запись, без барьера

    public void SetVolatile() => Volatile.Write(ref _flag, true);   // запись с release-семантикой
}
