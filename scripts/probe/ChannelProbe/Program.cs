// Стенд главы 27 «Очереди и фоновая обработка».
//
// Три вопроса, на которые отвечает прогон (а не память):
//   1. Что именно происходит при переполнении bounded-канала в каждом FullMode.
//   2. Меняют ли флаги SingleReader/SingleWriter реализацию канала (и какую).
//   3. Как выглядит батчинг «до N элементов или T мс» и сколько пачек он даёт.

using System.Threading.Channels;

// Счётчик расхождений: в конце процесс завершится кодом 1, если что-то не сошлось
var failures = 0;

// Счётчик выполненных проверок
var checks = 0;

// Печать одной проверки: имя, совпало ли ожидание, что получилось
void Check(string name, bool ok, string details)
{
    Console.WriteLine((ok ? "ok    " : "ПРОВАЛ") + " | " + name + " | " + details);   // строка результата
    checks++;                                                                         // считаем проверки
    if (!ok) failures++;                                                              // расхождение копится в счётчик
}

// Прочитать всё, что сейчас лежит в канале, и вернуть как строку
string Contents(Channel<int> ch)
{
    var items = new List<int>();                                                      // сюда собираем прочитанное
    while (ch.Reader.TryRead(out var item)) items.Add(item);                          // выгребаем до пустоты
    return items.Count == 0 ? "(пусто)" : string.Join(",", items);                    // печатаем содержимое
}

// ---------- 1. FullMode: что происходит при переполнении ----------
Console.WriteLine("== 1. Канал на 2 места, пишем 1, 2, 3 ==");
Check("по умолчанию FullMode = Wait",                                             // ожидание: значение по умолчанию
    new BoundedChannelOptions(2).FullMode == BoundedChannelFullMode.Wait,           // читаем из опций
    "FullMode = " + new BoundedChannelOptions(2).FullMode);                         // что получилось

// Каждый режим проверяем одинаково: два элемента влезают, третий — уже переполнение
foreach (var mode in new[]
         {
             BoundedChannelFullMode.Wait,        // производитель ждёт места
             BoundedChannelFullMode.DropNewest,  // вытесняется последний, что успел лечь
             BoundedChannelFullMode.DropOldest,  // вытесняется самый старый
             BoundedChannelFullMode.DropWrite,   // отбрасывается сам записываемый
         })
{
    var ch = Channel.CreateBounded<int>(new BoundedChannelOptions(2) { FullMode = mode });  // канал на два места
    var r1 = ch.Writer.TryWrite(1);                                                  // первый элемент — влезает
    var r2 = ch.Writer.TryWrite(2);                                                  // второй — влезает
    var r3 = ch.Writer.TryWrite(3);                                                  // третий — переполнение
    Console.WriteLine(mode + ": TryWrite 1/2/3 = " + r1 + "/" + r2 + "/" + r3 +
                      " -> в канале: " + Contents(ch));                              // что осталось в канале
}

// ---------- 2. Флаги SingleReader/SingleWriter ----------
Console.WriteLine("== 2. Какой тип канала получается при флагах ==");
var boundedPlain = Channel.CreateBounded<int>(new BoundedChannelOptions(10));                             // bounded без флагов
var boundedFlags = Channel.CreateBounded<int>(new BoundedChannelOptions(10) { SingleReader = true, SingleWriter = true });  // bounded с флагами
var unboundedPlain = Channel.CreateUnbounded<int>(new UnboundedChannelOptions());                         // unbounded без флагов
var unboundedSingle = Channel.CreateUnbounded<int>(new UnboundedChannelOptions { SingleReader = true });  // unbounded, один читатель
Console.WriteLine("bounded, без флагов:      " + boundedPlain.GetType().Name);                            // имя реализации
Console.WriteLine("bounded, оба флага:       " + boundedFlags.GetType().Name);                            // имя реализации
Console.WriteLine("unbounded, без флагов:    " + unboundedPlain.GetType().Name);                          // имя реализации
Console.WriteLine("unbounded, SingleReader:  " + unboundedSingle.GetType().Name);                         // имя реализации
Check("у bounded флаги тип не меняют",                                                                    // ожидание: одна и та же реализация
    boundedPlain.GetType() == boundedFlags.GetType(),                                                     // сравниваем типы
    boundedPlain.GetType().Name + " == " + boundedFlags.GetType().Name);                                  // что получилось
Check("у unbounded SingleReader меняет реализацию",                                                       // ожидание: другая реализация
    unboundedPlain.GetType() != unboundedSingle.GetType(),                                                // типы различаются
    unboundedPlain.GetType().Name + " != " + unboundedSingle.GetType().Name);                             // что получилось


// ---------- 3. Батчинг «до 50 элементов или 100 мс» ----------
Console.WriteLine("== 3. Батчинг по количеству И по времени ==");

// Воркер батчинга: копит до maxBatch элементов, но не дольше maxWait
async Task<(List<int> Sizes, List<string> Causes)> BatchAsync(
    ChannelReader<int> reader, int maxBatch, TimeSpan maxWait, CancellationToken ct)
{
    var sizes = new List<int>();                                                      // размеры отправленных пачек
    var causes = new List<string>();                                                  // почему пачка ушла
    var buffer = new List<int>(maxBatch);                                             // накопитель текущей пачки

    while (await reader.WaitToReadAsync(ct))                                          // ждём, пока в канале есть хотя бы один элемент
    {
        var cause = "по количеству";                                                  // по умолчанию пачка уходит полной
        var deadline = DateTime.UtcNow + maxWait;                                     // дедлайн текущей пачки
        while (buffer.Count < maxBatch)                                               // добираем пачку
        {
            while (buffer.Count < maxBatch && reader.TryRead(out var item))           // забираем всё, что уже готово
                buffer.Add(item);                                                     // складываем в накопитель
            if (buffer.Count == maxBatch) break;                                      // набрали максимум — отправляем

            var left = deadline - DateTime.UtcNow;                                    // сколько осталось до дедлайна
            if (left <= TimeSpan.Zero) { cause = "по таймауту"; break; }              // время вышло — отправляем что есть

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);  // свой токен на ожидание
            timeout.CancelAfter(left);                                                // отменится по дедлайну пачки
            try
            {
                if (!await reader.WaitToReadAsync(timeout.Token))                     // ждём следующий элемент не дольше дедлайна
                {
                    cause = "канал закрыт";                                            // писатель закрыл канал — добирать нечего
                    break;                                                            // выходим из внутреннего цикла
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)      // отменил таймер, а не остановка
            {
                cause = "по таймауту";                                                // значит, пачка уходит по времени
                break;                                                                // выходим из внутреннего цикла
            }
        }

        sizes.Add(buffer.Count);                                                      // отправили пачку такого размера
        causes.Add(cause);                                                            // и запомнили причину
        buffer.Clear();                                                               // накопитель снова пуст
    }

    if (buffer.Count > 0) { sizes.Add(buffer.Count); causes.Add("хвост после Complete"); }  // остаток после закрытия канала
    return (sizes, causes);                                                           // отдаём размеры и причины
}


// Канал для опыта: один писатель, один читатель
var batched = Channel.CreateBounded<int>(new BoundedChannelOptions(1000) { SingleReader = true, SingleWriter = true });
var worker = BatchAsync(batched.Reader, maxBatch: 50, maxWait: TimeSpan.FromMilliseconds(100), CancellationToken.None);

for (var i = 0; i < 150; i++) await batched.Writer.WriteAsync(i);                      // 150 подряд — должны дать пачки по 50
await Task.Delay(300);                                                                // пауза: накопленное уходит по таймауту
for (var i = 0; i < 3; i++) await batched.Writer.WriteAsync(i);                        // 3 элемента, и снова тишина
await Task.Delay(300);                                                                // ждём, пока сработает таймаут
for (var i = 0; i < 2; i++) await batched.Writer.WriteAsync(i);                        // ещё 2 элемента
batched.Writer.Complete();                                                            // закрываем канал: остаток уходит хвостом

var (sizes, causes) = await worker;                                                   // дождались, пока воркер закончит
var report = string.Join(", ", sizes.Zip(causes, (size, cause) => size + " (" + cause + ")"));  // «50 (по количеству), …»
Console.WriteLine("пачки: " + report);                                                // печатаем размеры и причины
Console.WriteLine("всего элементов: " + sizes.Sum());                                 // сумма должна совпасть с отправленным
Check("сумма размеров пачек = 155 (ничего не потеряно)",                               // ожидание: все элементы обработаны
    sizes.Sum() == 155,                                                               // сверяем сумму
    "сумма = " + sizes.Sum());                                                        // что получилось
Check("полных пачек по 50 — три",                                                      // ожидание: 150 = 50 + 50 + 50
    sizes.Count(s => s == 50) == 3,                                                   // считаем полные пачки
    "пачек по 50: " + sizes.Count(s => s == 50));                                     // что получилось
Check("пачка из 3 ушла по таймауту",                                                   // ожидание: работает дедлайн
    causes.Contains("по таймауту"),                                                    // ищем причину «по таймауту»
    "причины: " + string.Join(" | ", causes));                                        // что получилось

// Итог: код возврата 1 при любом расхождении
Console.WriteLine("Проверок: " + checks + ", расхождений: " + failures);               // итоговая строка
return failures == 0 ? 0 : 1;                                                          // 0 — всё сошлось
