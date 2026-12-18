// Стенд главы 17 «Точка входа и хостинг приложения»: PeriodicTimer в фоновом воркере.
//
// Вопросы, на которые отвечает прогон (а не память):
//   1. Форма API: тип, метод ожидания, что с неверным периодом.
//   2. Держит ли таймер период, если обработчик медленнее периода, и копятся ли пропущенные тики.
//   3. Что происходит при втором одновременном ожидании и при Dispose.
//   4. Сколько байт аллоцирует ожидание тика.
//   5. Чем цикл с PeriodicTimer отличается от цикла с Task.Delay (период = период + работа).

using System.Collections.Concurrent;
using System.Diagnostics;

var failures = 0;                                                                      // счётчик расхождений: код возврата 1, если он не ноль
var checks = 0;                                                                        // счётчик выполненных проверок

// Печать одной проверки: имя, совпало ли ожидание, что получилось на самом деле.
void Check(string name, bool ok, string details)
{
    Console.WriteLine((ok ? "ok    " : "ПРОВАЛ") + " | " + name + " | " + details);    // строка результата
    checks++;                                                                          // ещё одна проверка
    if (!ok) failures++;                                                               // расхождение запоминаем
}

// 1. Форма API — то, что видно в коде и в документации типа.
var type = typeof(PeriodicTimer);                                                      // разбираем сам тип таймера
Check("тип лежит в System.Threading", type.Namespace == "System.Threading", type.FullName ?? "null");

var wait = type.GetMethod("WaitForNextTickAsync");                                     // метод, который ждёт следующий тик
Check("WaitForNextTickAsync возвращает ValueTask<bool>",
    wait?.ReturnType == typeof(ValueTask<bool>),                                       // именно ValueTask<bool>, а не Task
    wait?.ReturnType.ToString() ?? "метода нет");

var periodProp = type.GetProperty("Period");                                           // свойство с текущим периодом
Check("Period можно менять после создания (.NET 8+)",
    periodProp is { CanWrite: true },                                                  // сеттер есть — период меняется на ходу
    periodProp is null ? "свойства нет" : "тип " + periodProp.PropertyType.Name);

Check("реализует IDisposable, но не IAsyncDisposable",
    typeof(IDisposable).IsAssignableFrom(type) && !typeof(IAsyncDisposable).IsAssignableFrom(type),
    "интерфейсы: " + string.Join(", ", type.GetInterfaces().Select(i => i.Name)));

using (var p = new PeriodicTimer(TimeSpan.FromMilliseconds(50)))                       // создаём таймер с периодом 50 мс
{
    Check("Period хранит переданный интервал", p.Period == TimeSpan.FromMilliseconds(50), p.Period.ToString());
}

// Смена периода на ходу: таймер создан с 1000 мс, сразу переставлен на 20 мс — тики идут по новому периоду.
var changed = new List<double>();                                                      // моменты тиков после смены периода
using (var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1000)))                  // стартовый период — секунда
{
    timer.Period = TimeSpan.FromMilliseconds(20);                                      // меняем период до первого ожидания
    var sw = Stopwatch.StartNew();                                                     // секундомер от смены периода
    for (var i = 0; i < 3; i++)                                                        // три тика
    {
        await timer.WaitForNextTickAsync();                                            // ждём тик
        changed.Add(sw.Elapsed.TotalMilliseconds);                                     // запоминаем момент
    }
}
Check("новый Period действует со следующего тика",
    changed[2] < 120,                                                                  // при старом периоде третий тик был бы через 3 секунды
    "моменты: " + string.Join(", ", changed.Select(x => x.ToString("0"))));

// Неверный период отклоняется конструктором, а не «молча живёт».
try
{
    using var zero = new PeriodicTimer(TimeSpan.Zero);                                 // период 0 мс — недопустим
    Check("период 0 мс отклоняется", false, "исключения не было");                     // сюда попадать не должны
}
catch (Exception ex)
{
    Check("период 0 мс отклоняется", ex is ArgumentOutOfRangeException,                // ожидаем ArgumentOutOfRangeException
        ex.GetType().Name + ": " + (ex.Message.Length > 70 ? ex.Message[..70] : ex.Message));
}

// 2. Тики идут с заданным периодом. Ожидание стартует с первого тика, а не сразу.
var intervals = new List<double>();                                                    // сюда пишем моменты тиков, мс от старта
using (var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20)))                    // период 20 мс
{
    var sw = Stopwatch.StartNew();                                                     // секундомер от старта ожидания
    for (var i = 0; i < 5; i++)                                                        // берём пять тиков подряд
    {
        await timer.WaitForNextTickAsync();                                            // ждём очередной тик
        intervals.Add(sw.Elapsed.TotalMilliseconds);                                   // запоминаем момент тика
    }
}
var deltas = new List<double>();                                                       // интервалы между соседними тиками
for (var i = 1; i < intervals.Count; i++) deltas.Add(intervals[i] - intervals[i - 1]); // разность соседних моментов
Check("интервалы между тиками близки к периоду",
    deltas.All(d => d > 10 && d < 45),                                                 // на нагруженной машине допускаем разброс 10–45 мс
    "моменты: " + string.Join(", ", intervals.Select(x => x.ToString("0"))));
Check("первый тик приходит не сразу, а через период",
    intervals[0] > 5,                                                                  // ожидание не завершается мгновенно
    "первый тик на " + intervals[0].ToString("0") + " мс");

// 3. Медленный обработчик. Пока обработка идёт, тики продолжают идти, но копятся не все:
//    период 100 мс, обработка 350 мс, окно наблюдения 1200 мс.
var swSlow = Stopwatch.StartNew();                                                     // отдельный секундомер для окна наблюдения
var slowTicks = 0;                                                                     // сколько тиков успели обработать
using (var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100)))                   // период 100 мс
{
    while (swSlow.ElapsedMilliseconds < 1200)                                          // наблюдаем 1200 мс
    {
        await timer.WaitForNextTickAsync();                                            // ждём тик
        slowTicks++;                                                                   // считаем обработанные тики
        await Task.Delay(350);                                                         // «работа» в три с половиной периода
    }
}
Check("медленный обработчик получает меньше тиков, чем было бы без пропусков",
    slowTicks >= 2 && slowTicks <= 6,                                                  // без пропусков было бы 12
    "тиков за 1200 мс: " + slowTicks + " (без пропусков было бы 12)");


// 4. Второй одновременный ожидающий отклоняется: у таймера ровно один потребитель.
using (var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100)))                   // период 100 мс
{
    var first = timer.WaitForNextTickAsync().AsTask();                                  // первый встал в ожидание
    try
    {
        await timer.WaitForNextTickAsync();                                            // второй встаёт в ожидание рядом
        Check("второй одновременный ожидающий отклоняется", false, "исключения не было");
    }
    catch (Exception ex)
    {
        Check("второй одновременный ожидающий отклоняется", ex is InvalidOperationException,
            ex.GetType().Name + ": " + (ex.Message.Length > 70 ? ex.Message[..70] : ex.Message));
    }
    await first;                                                                       // даём первому ожидающему завершиться
}

// 5. Dispose будит ожидающего и отвечает false — цикл воркера сам понимает, что пора выходить.
var stopping = new PeriodicTimer(TimeSpan.FromMilliseconds(1000));                      // период большой, чтобы ожидание точно висело
var pending = stopping.WaitForNextTickAsync().AsTask();                                 // кто-то уже ждёт тик
stopping.Dispose();                                                                    // освобождаем таймер (как при остановке хоста)
var gotTick = await pending;                                                            // ожидание обязано завершиться
Check("Dispose завершает ожидание значением false", !gotTick, "результат: " + gotTick);

// Отмена ожидания токеном остановки: тик не приходит — приходит OperationCanceledException.
using (var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50)))                    // период 50 мс
{
    using var cts = new CancellationTokenSource();                                     // свой источник отмены
    cts.Cancel();                                                                      // отменяем до начала ожидания
    try
    {
        await timer.WaitForNextTickAsync(cts.Token);                                   // ждём тик с отменённым токеном
        Check("отмена ожидания токеном даёт исключение", false, "исключения не было");
    }
    catch (Exception ex)
    {
        Check("отмена ожидания токеном даёт исключение", ex is OperationCanceledException, ex.GetType().Name);
    }
}

// 6. Аллокации: ожидание тика не должно создавать объекты (ValueTask, а не Task).
//    Замер требует одного потока, поэтому продолжаем цикл через свой SynchronizationContext.
static async Task<long> AllocationsForTicksAsync(int periodMs, int count)               // сколько байт выделил цикл ожиданий
{
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(periodMs));            // таймер того же вида, что в воркере
    await timer.WaitForNextTickAsync();                                                 // первый тик — разогрев (JIT, кэши)
    var before = GC.GetAllocatedBytesForCurrentThread();                                // сколько байт выделено до цикла
    for (var i = 0; i < count; i++) await timer.WaitForNextTickAsync();                 // ровно count ожиданий
    return GC.GetAllocatedBytesForCurrentThread() - before;                             // разница и есть аллокации цикла
}
var pump = new PumpContext();                                                           // однопоточный контекст для продолжений
SynchronizationContext.SetSynchronizationContext(pump);                                 // все await вернутся в этот же поток
var allocTask = AllocationsForTicksAsync(5, 100);                                       // 100 тиков по 5 мс
pump.RunUntil(allocTask);                                                               // крутим очередь, пока задача не готова
SynchronizationContext.SetSynchronizationContext(null);                                // возвращаем контекст как был
var allocated = allocTask.Result;                                                       // результат замера, байт
Check("ожидание тика не аллоцирует", allocated == 0, "100 тиков: " + allocated + " Б");

// Блокировать ValueTask нельзя: GetAwaiter().GetResult() на незавершённом ожидании — исключение.
using (var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50)))                    // период 50 мс
{
    try
    {
        timer.WaitForNextTickAsync().GetAwaiter().GetResult();                          // ждём тик «как Task» — так нельзя
        Check("блокировать ожидание тика нельзя", false, "исключения не было");
    }
    catch (Exception ex)
    {
        Check("блокировать ожидание тика нельзя", ex is InvalidOperationException,     // ValueTask — только await
            ex.GetType().Name + ": " + (ex.Message.Length > 70 ? ex.Message[..70] : ex.Message));
    }
}

// 7. PeriodicTimer против Task.Delay: период 50 мс, работа 30 мс, десять итераций.
var swDelay = Stopwatch.StartNew();                                                    // цикл «сделал работу — поспал»
for (var i = 0; i < 10; i++)                                                           // десять итераций
{
    await Task.Delay(50);                                                               // «период» цикла — пауза 50 мс
    await Task.Delay(30);                                                               // «работа» на 30 мс
}
var delayMs = swDelay.Elapsed.TotalMilliseconds;                                        // суммарное время цикла с Task.Delay

var swTimer = Stopwatch.StartNew();                                                    // цикл на PeriodicTimer с теми же работами
using (var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50)))                    // период 50 мс, а не «период + работа»
{
    for (var i = 0; i < 10; i++)                                                        // те же десять итераций
    {
        await timer.WaitForNextTickAsync();                                             // ждём начало следующего периода
        await Task.Delay(30);                                                           // «работа» те же 30 мс
    }
}
var timerMs = swTimer.Elapsed.TotalMilliseconds;                                        // суммарное время цикла с PeriodicTimer
Check("PeriodicTimer держит период, Task.Delay его накапливает",
    timerMs < delayMs,                                                                  // ожидание: ~500 мс против ~800 мс
    "Task.Delay: " + delayMs.ToString("0") + " мс, PeriodicTimer: " + timerMs.ToString("0") + " мс");

// Итог прогона: код возврата 1, если хоть одна проверка не сошлась.
Console.WriteLine($"Проверок: {checks}, расхождений: {failures}");
return failures == 0 ? 0 : 1;


// Однопоточный контекст для замера аллокаций: все продолжения async-метода выполняются здесь же,
// поэтому GC.GetAllocatedBytesForCurrentThread() считает именно этот цикл ожиданий.
sealed class PumpContext : SynchronizationContext
{
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();   // очередь продолжений
    private readonly SemaphoreSlim _signal = new(0);                                                 // будим того, кто крутит очередь

    public override void Post(SendOrPostCallback d, object? state)                                   // сюда попадает продолжение после await
    {
        _queue.Enqueue((d, state));                                                                  // кладём продолжение в очередь
        _signal.Release();                                                                           // сообщаем: есть работа
    }

    public void RunUntil(Task task)                                                                  // крутим очередь, пока задача не завершится
    {
        while (!task.IsCompleted)                                                                    // пока задача не готова
        {
            _signal.Wait(50);                                                                        // ждём продолжение (или таймаут)
            while (_queue.TryDequeue(out var item)) item.Callback(item.State);                       // выполняем всё, что накопилось
        }
        while (_queue.TryDequeue(out var item)) item.Callback(item.State);                           // добираем остаток очереди
    }
}

