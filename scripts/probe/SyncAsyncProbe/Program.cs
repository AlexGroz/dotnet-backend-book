// Стенд главы 3: синхронный вызов против асинхронного — что покупается и чем платится.
//
// Семь вопросов, на которые отвечает прогон (а не память):
//   1. Складываются ли задержки в последовательной цепочке вызовов.
//   2. Что меняет параллельность (и чего она не меняет).
//   3. Как перемножается доступность цепочки — арифметика, не измерение.
//   4. Насколько быстро отвечает сервис, который не ждёт работу (202 Accepted).
//   5. Что делает очередь со всплеском нагрузки.
//   6. Чем платится за очередь «в памяти» — теряется всё необработанное.
//   7. Что даёт подтверждение (ack) — не теряется, но приходит дважды.

using System.Diagnostics;                                         // Stopwatch — замеры
using System.Threading.Channels;                                  // канал — очередь в памяти процесса

var failures = 0;                                                 // счётчик расхождений
var checks = 0;                                                   // счётчик проверок

void Check(string name, bool ok, string details)                  // печать одной проверки
{
    Console.WriteLine((ok ? "ok     | " : "ПРОВАЛ | ") + name + " | " + details);   // строка отчёта
    checks++;                                                     // считаем проверки
    if (!ok) failures++;                                          // расхождение копится
}

async Task Hop(int ms) => await Task.Delay(ms);                    // «сервис»: отвечает через ms

// ---------- 1-2. Задержка цепочки: последовательно и параллельно ----------
const int hop = 40;                                               // задержка одного звена
var sw = Stopwatch.StartNew();                                    // начинаем замер
await Hop(hop);                                                   // звено 1
await Hop(hop);                                                   // звено 2 — ждём первого
await Hop(hop);                                                   // звено 3 — ждём второго
var sequential = sw.ElapsedMilliseconds;                          // сколько заняла цепочка

sw.Restart();                                                     // новый замер
await Task.WhenAll(Hop(hop), Hop(hop), Hop(hop));                 // три звена одновременно
var parallel = sw.ElapsedMilliseconds;                            // сколько заняли вместе

Check("последовательная цепочка складывает задержки",             // ожидание: сумма
      sequential >= 3 * hop,                                      // измерение не меньше 120 мс
      $"3 звена по {hop} мс = {sequential} мс");                   // что получилось

Check("параллельные вызовы не складываются",                      // ожидание: как одно звено
      parallel < 2 * hop,                                         // меньше 80 мс
      $"3 звена по {hop} мс параллельно = {parallel} мс");         // что получилось

// ---------- 3. Доступность цепочки ----------
double Chain(double one, int hops) => Math.Pow(one, hops);        // доступность цепочки из hops звеньев
var chain999 = Chain(0.999, 5);                                   // пять звеньев по 99.9 %
var chain99 = Chain(0.99, 5);                                     // пять звеньев по 99 %
Check("арифметика: доступность цепочки перемножается",            // это счёт, а не измерение
      Math.Round(chain999, 4) == 0.995 && Math.Round(chain99, 3) == 0.951,   // сверяем с ручным счётом
      $"0.999^5 = {chain999:F4}, 0.99^5 = {chain99:F4}");          // что получилось


// ---------- 4. Ответ не ждёт работы ----------
var inbox = Channel.CreateUnbounded<int>();                       // очередь «в памяти»
var workDone = false;                                             // признак «работа закончена»

_ = Task.Run(async () =>                                          // фоновая обработка
{
    await inbox.Reader.ReadAsync();                               // ждём первую заявку
    await Task.Delay(150);                                        // долгая работа — 150 мс
    workDone = true;                                              // работа выполнена
});

sw.Restart();                                                     // замер приёма заявки
await inbox.Writer.WriteAsync(42);                                // принимаем заявку в очередь
var acceptMs = sw.ElapsedMilliseconds;                            // сколько занял приём
var doneAtAccept = workDone;                                      // закончена ли работа в этот момент
Check("асинхронный ответ не ждёт работы",                         // ответ отдаём сразу
      acceptMs < 20 && !doneAtAccept,                             // приняли быстро, работа ещё идёт
      $"принято за {acceptMs} мс, работа заняла 150 мс");          // что получилось
await Task.Delay(250);                                            // ждём, пока обработка закончится
Check("но работа всё равно выполнилась", workDone,                 // заявка не потерялась
      $"работа выполнена: {workDone}");                            // что получилось

// ---------- 5. Всплеск: напрямую против очереди ----------
var syncPeak = 0;                                                 // пик одновременной работы напрямую
var syncNow = 0;                                                  // сколько работает прямо сейчас
await Task.WhenAll(Enumerable.Range(0, 100).Select(async _ =>     // 100 одновременных «запросов»
{
    var now = Interlocked.Increment(ref syncNow);                 // вошли в работу
    if (now > syncPeak) syncPeak = now;                           // запомнили пик
    await Task.Delay(20);                                         // работа 20 мс
    Interlocked.Decrement(ref syncNow);                           // вышли из работы
}));

const int workers = 4;                                            // столько обработчиков у очереди
var options = new BoundedChannelOptions(10) { FullMode = BoundedChannelFullMode.Wait };   // очередь на 10, пишущий ждёт
var burst = Channel.CreateBounded<int>(options);                  // очередь с ограничением
var peak = 0;                                                     // пик при обработке из очереди
var inWork = 0;                                                   // сколько в работе сейчас
var processed = 0;                                                // сколько обработано всего

var consumers = Enumerable.Range(0, workers).Select(async _ =>    // четыре обработчика
{
    await foreach (var item in burst.Reader.ReadAllAsync())       // берут заявки, пока очередь открыта
    {
        var now = Interlocked.Increment(ref inWork);              // вошли в работу
        if (now > peak) peak = now;                               // запомнили пик
        await Task.Delay(20);                                     // работа 20 мс
        Interlocked.Increment(ref processed);                     // заявка обработана
        Interlocked.Decrement(ref inWork);                        // вышли из работы
    }
}).ToArray();

for (var i = 0; i < 100; i++)                                     // 100 заявок подряд
{
    await burst.Writer.WriteAsync(i);                             // при полной очереди пишущий ждёт
}
burst.Writer.Complete();                                          // заявок больше не будет
await Task.WhenAll(consumers);                                    // ждём, пока разберут всё
Check("очередь сглаживает всплеск",                               // пик ограничен числом обработчиков
      syncPeak == 100 && peak <= workers && processed == 100,     // напрямую 100, через очередь <= 4
      $"напрямую пик {syncPeak}, через очередь пик {peak} при {workers} обработчиках, обработано {processed} из 100");

// ---------- 6. Очередь в памяти: что теряется при падении ----------
var memory = Channel.CreateUnbounded<int>();                      // очередь живёт в памяти процесса
for (var n = 0; n < 100; n++)                                     // приняли 100 заявок
{
    await memory.Writer.WriteAsync(n);                            // положили в очередь
}
var takenInWork = 0;                                              // сколько забрали в работу
for (var n = 0; n < 40; n++)                                      // забрали 40
{
    memory.Reader.TryRead(out _);                                 // сообщение ушло из очереди в работу
    takenInWork++;                                                // считаем забранные
}
// дальше «процесс упал»: очередь была в памяти, восстанавливать нечего
var lostInMemory = 100 - takenInWork;                             // всё необработанное потеряно
Check("без подтверждения при падении работа теряется",            // 40 в работе, 60 уже не вернуть
      lostInMemory == 60,                                         // сверяем с ожиданием
      $"в памяти: в работе {takenInWork} из 100, потеряно {lostInMemory}");   // что получилось

// ---------- 7. Подтверждение: не теряется, но приходит дважды ----------
var broker = new Queue<int>();                                    // очередь «в брокере» — вне процесса
for (var n = 0; n < 100; n++)                                     // 100 сообщений лежат в брокере
{
    broker.Enqueue(n);                                            // кладём по одному
}
var inFlight = new List<int>();                                   // взяли в работу, ack ещё не отправили
for (var n = 0; n < 40; n++)                                      // забрали 40
{
    inFlight.Add(broker.Dequeue());                               // сообщение помечено как «в работе»
}
for (var n = 0; n < 10; n++)                                      // 10 успели подтвердить
{
    inFlight.RemoveAt(0);                                         // ack получен — брокер удалил сообщение
}
foreach (var id in inFlight)                                      // «падение»: брокер вернул неподтверждённые
{
    broker.Enqueue(id);                                           // они снова в очереди
}
var lostWithAck = 100 - 10 - broker.Count;                        // сколько не осталось нигде
Check("с подтверждением ничего не теряется, но 30 придут повторно",   // потеряно 0, дубликаты есть
      lostWithAck == 0 && broker.Count == 90,                     // 10 обработано, 90 снова в очереди
      $"потеряно {lostWithAck}, в очереди снова {broker.Count} (из них 30 — повторно)");   // что получилось

Console.WriteLine($"\nПроверок: {checks}, расхождений: {failures}");   // итог прогона
return failures == 0 ? 0 : 1;                                      // код возврата стенда
