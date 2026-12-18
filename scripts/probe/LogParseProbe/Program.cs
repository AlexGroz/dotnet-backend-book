// Стенд глав 7 «Аллокации на практике» (.NET) и 7 «ref struct и Span» (C#): парсинг лога без аллокаций.
//
// Вопросы, на которые отвечает прогон (а не память):
//   1. Сколько стоит наивный путь «File.ReadAllLines + Split» на 200 000 строк.
//   2. Сколько аллоцирует байтовый путь: FileStream порциями из ArrayPool + ReadOnlySpan<byte> + Utf8Parser.
//   3. Сколько аллоцирует путь с ReadOnlyMemory<byte> (файл целиком в памяти).
//   4. Что стоит stackalloc и бокс структуры.
//   5. Совпадают ли результаты всех путей — иначе «быстрый» парсер просто врёт.

using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics;
using System.Globalization;

var failures = 0;                                                                       // счётчик расхождений
var checks = 0;                                                                         // счётчик проверок

// Печать одной проверки: имя, совпало ли ожидание, что получилось.
void Check(string name, bool ok, string details)
{
    Console.WriteLine((ok ? "ok    " : "ПРОВАЛ") + " | " + name + " | " + details);     // строка результата
    checks++;                                                                           // ещё одна проверка
    if (!ok) failures++;                                                                // расхождение запоминаем
}

const int Lines = 200_000;                                                              // строк в логе
var path = Path.Combine(Path.GetTempPath(), "logparse-probe.log");                      // файл стенда

// Генерация лога: одна строка — одна запись вида «... INFO sensor=123 temp=73.5».
using (var w = new StreamWriter(path, false, new System.Text.UTF8Encoding(false)))      // пишем без BOM
{
    for (var i = 0; i < Lines; i++)                                                     // ровно Lines строк
    {
        var temp = (20 + i % 800 / 10.0).ToString("0.0", CultureInfo.InvariantCulture); // температура вида 73.5
        w.WriteLine($"2024-05-01T12:00:03.123Z INFO sensor={100 + i % 900} temp={temp}"); // одна строка лога
    }
}
var size = new FileInfo(path).Length;                                                   // размер файла в байтах
Check("файл сгенерирован", size > 5_000_000, $"строк {Lines}, размер {size / 1024 / 1024.0:0.0} МБ");

// ---------- 1. Наивный путь: File.ReadAllLines + Split + Parse ----------
var before = GC.GetAllocatedBytesForCurrentThread();                                    // байты до наивного разбора
var sw = Stopwatch.StartNew();                                                          // время наивного разбора
var naive = ParseNaive(path);                                                           // сам наивный разбор
sw.Stop();                                                                              // конец замера времени
var naiveAlloc = GC.GetAllocatedBytesForCurrentThread() - before;                       // и его аллокации
var naiveMs = sw.Elapsed.TotalMilliseconds;                                             // время наивного пути, мс
Check("наивный путь разобрал все строки", naive.Count == Lines,
    $"строк {naive.Count}, сумма датчиков {naive.SensorSum}, аллокации {naiveAlloc / 1024.0 / 1024.0:0.0} МБ, {naiveMs:0} мс");

// ---------- 2. Байтовый путь: ArrayPool + ReadOnlySpan<byte> + Utf8Parser ----------
sw.Restart();                                                                           // время байтового разбора
var bytes = ParseBytes(path);                                                           // поток порциями по 64 КБ
sw.Stop();                                                                              // конец замера времени
var bytesMs = sw.Elapsed.TotalMilliseconds;                                             // время байтового пути, мс
Check("байтовый путь разобрал все строки и ничего не аллоцировал",
    bytes.Count == Lines && bytes.Alloc == 0,                                           // замер внутри: чтение и разбор
    $"строк {bytes.Count}, аллокации разбора {bytes.Alloc} Б, {bytesMs:0} мс");

// ---------- 3. ReadOnlyMemory<byte>: файл целиком в арендованном буфере ----------
sw.Restart();                                                                           // время разбора из памяти
var memory = ParseMemory(path);                                                         // весь файл в одном окне
sw.Stop();                                                                              // конец замера времени
Check("ReadOnlyMemory-путь разобрал все строки, разбор не аллоцирует",
    memory.Count == Lines && memory.ParseAlloc == 0,                                    // буфер — отдельная строка ниже
    $"строк {memory.Count}, аллокации разбора {memory.ParseAlloc} Б, {sw.Elapsed.TotalMilliseconds:0} мс");
Check("аренда под файл 10 МБ даёт массив 16 МБ и аллокацию",
    memory.BufferLength == 16 * 1024 * 1024 && memory.RentAlloc >= 16 * 1024 * 1024,     // округление вверх до степени двойки
    $"массив {memory.BufferLength} Б, аллокация {memory.RentAlloc} Б");

// Пул переиспользует буферы: те же размеры после возврата — тот же экземпляр.
var allReused = true;                                                                   // переиспользованы ли все размеры
foreach (var mb in new[] { 1, 2, 4, 8, 16 })
{
    var first = ArrayPool<byte>.Shared.Rent(mb * 1024 * 1024);                          // берём буфер размера mb МБ
    ArrayPool<byte>.Shared.Return(first);                                               // возвращаем в пул
    var second = ArrayPool<byte>.Shared.Rent(mb * 1024 * 1024);                         // просим тот же размер снова
    allReused &= ReferenceEquals(first, second);                                        // тот же экземпляр — да
    ArrayPool<byte>.Shared.Return(second);                                              // возвращаем после замера
}
Check("пул переиспользует буферы от 1 до 16 МБ", allReused,
    "1, 2, 4, 8, 16 МБ: после возврата приходит тот же экземпляр");

// Повторная аренда размера под файл: буфер уже в пуле, поэтому 0 Б.
var rentedOnce = ArrayPool<byte>.Shared.Rent((int)size);                                // первая аренда — аллокация (см. выше)
ArrayPool<byte>.Shared.Return(rentedOnce);                                              // вернули в пул
before = GC.GetAllocatedBytesForCurrentThread();                                        // байты до повторной аренды
var rentedAgain = ArrayPool<byte>.Shared.Rent((int)size);                               // просим тот же размер снова
var againAlloc = GC.GetAllocatedBytesForCurrentThread() - before;                       // сколько стоила повторная аренда
Check("повторная аренда буфера того же размера не аллоцирует",
    againAlloc == 0 && ReferenceEquals(rentedOnce, rentedAgain),                        // буфер пришёл из пула
    $"{againAlloc} Б, тот же экземпляр: {ReferenceEquals(rentedOnce, rentedAgain)}, размер {rentedAgain.Length} Б");
ArrayPool<byte>.Shared.Return(rentedAgain);                                             // вернуть буфер после проверки

// ---------- 4. Все три пути дают один ответ ----------
var same = naive.Count == bytes.Count && bytes.Count == memory.Count                   // строки совпали
    && naive.SensorSum == bytes.SensorSum && bytes.SensorSum == memory.SensorSum       // сумма датчиков целая — точно
    && naive.TempSum == bytes.TempSum && bytes.TempSum == memory.TempSum               // суммы температур бит в бит
    && naive.Max == bytes.Max && bytes.Max == memory.Max;                               // и максимум тоже
Check("все три пути дают одинаковый результат", same,
    $"датчики {bytes.SensorSum}, температуры {bytes.TempSum:0.000}, максимум {bytes.Max}");

// ---------- 5. Время: байтовый путь против наивного ----------
Check("байтовый путь быстрее наивного", bytesMs < naiveMs,                              // время зависит от машины,
    $"наивный {naiveMs:0} мс против байтового {bytesMs:0} мс");                         // поэтому сравниваем два прогона

// ---------- 6. stackalloc: буфер на стеке не аллоцирует ничего ----------
var stackAlloc = StackAllocLoop();                                                      // 1000 разборов в буфере на стеке
Check("stackalloc в цикле не аллоцирует", stackAlloc == 0, $"1000 разборов: {stackAlloc} Б");

// ---------- 7. Бокс структуры ----------
before = GC.GetAllocatedBytesForCurrentThread();                                        // байты до бокса
object boxed = 42;                                                                      // int упакован в object — аллокация в куче
GC.KeepAlive(boxed);                                                                    // не даём оптимизатору выбросить бокс
var boxAlloc = GC.GetAllocatedBytesForCurrentThread() - before;                         // сколько это стоило
Check("бокс int стоит 24 Б", boxAlloc == 24, $"{boxAlloc} Б");

// ---------- 8. Split на одной строке ----------
const string Sample = "2024-05-01T12:00:03.123Z INFO sensor=42 temp=73.5";              // одна строка лога
before = GC.GetAllocatedBytesForCurrentThread();                                        // байты до цикла Split
var parts = 0;                                                                          // чтобы результат цикла не выбросили
for (var i = 0; i < 1000; i++) parts += Sample.Split(' ').Length;                       // 1000 разбиений строки
var splitAlloc = GC.GetAllocatedBytesForCurrentThread() - before;                       // сколько на это ушло
Check("Split одной строки аллоцирует и массив, и подстроки", splitAlloc > 0 && parts == 4000,
    $"1000 строк: {splitAlloc} Б, то есть {(double)splitAlloc / 1000:0} Б на строку (четыре поля)");

// Итог прогона.
Console.WriteLine($"Проверок: {checks}, расхождений: {failures}");
return failures == 0 ? 0 : 1;

// Наивный путь: весь файл в массив строк, потом Split и разбор каждой части.
static (long Count, long SensorSum, double TempSum, double Max) ParseNaive(string path)
{
    long count = 0, sensorSum = 0;                                                       // счётчик строк и сумма датчиков
    double tempSum = 0, max = double.MinValue;                                           // сумма и максимум температур
    foreach (var line in File.ReadAllLines(path))                                        // массив строк целиком в куче
    {
        count++;                                                                         // ещё одна строка
        foreach (var part in line.Split(' '))                                            // Split: массив и подстроки
        {
            if (part.StartsWith("sensor=", StringComparison.Ordinal))                    // поле датчика
            {
                sensorSum += int.Parse(part.AsSpan(7));                                  // разбор без новой подстроки
            }
            else if (part.StartsWith("temp=", StringComparison.Ordinal))                 // поле температуры
            {
                var t = double.Parse(part.AsSpan(5), CultureInfo.InvariantCulture);      // разбор double без GC
                tempSum += t;                                                            // копим сумму
                if (t > max) max = t;                                                    // и максимум
            }
        }
    }
    return (count, sensorSum, tempSum, max);                                             // итог наивного пути
}

// Байтовый путь: поток порциями из общего пула, разбор по ReadOnlySpan<byte>.
static (long Count, long SensorSum, double TempSum, double Max, long Alloc) ParseBytes(string path)
{
    long count = 0, sensorSum = 0;                                                       // счётчики и сумма датчиков
    double tempSum = 0, max = double.MinValue;                                           // сумма и максимум температур
    var pool = ArrayPool<byte>.Shared;                                                   // общий пул буферов .NET
    var buffer = pool.Rent(64 * 1024);                                                   // буфер на 64 КБ из пула
    try
    {
        using var fs = File.OpenRead(path);                                              // поток чтения файла (вне замера)
        var before = GC.GetAllocatedBytesForCurrentThread();                             // замер только чтения и разбора
        var filled = 0;                                                                  // сколько байт уже лежит в буфере
        int read;                                                                        // сколько байт пришло за раз
        while ((read = fs.Read(buffer, filled, buffer.Length - filled)) > 0)             // читаем в свободный хвост буфера
        {
            var total = filled + read;                                                   // всего байт в буфере
            var span = buffer.AsSpan(0, total);                                          // окно на буфер — без копии
            var start = 0;                                                               // начало очередной строки
            while (true)
            {
                var nl = span[start..].IndexOf((byte)'\n');                              // ищем перевод строки
                if (nl < 0) break;                                                       // не нашли — строка уйдёт в перенос
                ParseLine(span.Slice(start, nl), ref count, ref sensorSum, ref tempSum, ref max);   // разбираем строку
                start += nl + 1;                                                         // следующая строка начинается за \n
            }
            var rest = total - start;                                                    // хвост без перевода строки
            Buffer.BlockCopy(buffer, start, buffer, 0, rest);                            // переносим хвост в начало буфера
            filled = rest;                                                               // хвост станет началом следующей порции
            if (filled == buffer.Length) throw new InvalidOperationException("строка не влезает в буфер");   // защита от вечного цикла
        }
        var alloc = GC.GetAllocatedBytesForCurrentThread() - before;                     // аллокации цикла чтения и разбора
        return (count, sensorSum, tempSum, max, alloc);                                  // итог байтового пути
    }
    finally
    {
        pool.Return(buffer);                                                             // буфер обязательно возвращаем
    }
}


// ReadOnlyMemory-путь: файл целиком в арендованном буфере, строки вырезаются срезами окна.
static (long Count, long SensorSum, double TempSum, double Max, long RentAlloc, long ParseAlloc, int BufferLength) ParseMemory(string path)
{
    long count = 0, sensorSum = 0;                                                       // счётчики и сумма датчиков
    double tempSum = 0, max = double.MinValue;                                           // сумма и максимум температур
    using var fs = File.OpenRead(path);                                                  // поток для чтения целиком
    var length = (int)fs.Length;                                                         // размер файла в байтах
    var beforeRent = GC.GetAllocatedBytesForCurrentThread();                             // байты до аренды буфера
    var whole = ArrayPool<byte>.Shared.Rent(length);                                     // один большой буфер из пула
    var rentAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeRent;                 // аренда: 10 МБ пул не кэширует
    try
    {
        var before = GC.GetAllocatedBytesForCurrentThread();                             // байты до чтения и разбора
        fs.ReadExactly(whole.AsSpan(0, length));                                         // читаем весь файл за один вызов
        ReadOnlyMemory<byte> mem = whole.AsMemory(0, length);                            // «переносимое» окно на файл
        while (!mem.IsEmpty)                                                             // идём по строкам окна
        {
            var nl = mem.Span.IndexOf((byte)'\n');                                       // конец очередной строки
            if (nl < 0) break;                                                           // хвост без \n — стоп
            ParseLine(mem.Span[..nl], ref count, ref sensorSum, ref tempSum, ref max);   // разбираем строку
            mem = mem[(nl + 1)..];                                                       // сдвигаем окно вперёд
        }
        var parseAlloc = GC.GetAllocatedBytesForCurrentThread() - before;                // сам разбор — без аллокаций
        return (count, sensorSum, tempSum, max, rentAlloc, parseAlloc, whole.Length);    // итог пути из памяти
    }
    finally
    {
        ArrayPool<byte>.Shared.Return(whole);                                            // большой буфер возвращаем в пул
    }
}

// Разбор одной строки по байтам: поля ищутся как последовательности байтов, числа — через Utf8Parser.
static void ParseLine(ReadOnlySpan<byte> line, ref long count, ref long sensorSum, ref double tempSum, ref double max)
{
    count++;                                                                             // посчитали строку
    var i = line.IndexOf("sensor="u8);                                                   // начало поля датчика
    if (i >= 0)
    {
        var rest = line[(i + 7)..];                                                      // остаток после «sensor=»
        var end = rest.IndexOf((byte)' ');                                               // до пробела
        if (end > 0 && Utf8Parser.TryParse(rest[..end], out int sensor, out _))          // разбор int без аллокаций
        {
            sensorSum += sensor;                                                         // копим сумму датчиков
        }
    }
    var j = line.IndexOf("temp="u8);                                                     // начало поля температуры
    if (j >= 0)
    {
        if (Utf8Parser.TryParse(line[(j + 5)..], out double t, out _))                   // разбор double без аллокаций
        {
            tempSum += t;                                                                // копим сумму
            if (t > max) max = t;                                                        // и максимум
        }
    }
}

// Буфер на стеке: 1000 итераций с stackalloc не должны создать ни одного объекта.
static long StackAllocLoop()
{
    Span<byte> line = stackalloc byte[32];                                               // буфер на стеке, один раз на метод
    "sensor=42"u8.CopyTo(line);                                                          // прогреваем разбор до замера
    Utf8Parser.TryParse(line[7..9], out int warm, out _);                                // первая распаковка JIT — вне замера
    GC.KeepAlive(warm);                                                                  // результат прогрева не нужен
    var before = GC.GetAllocatedBytesForCurrentThread();                                 // байты до цикла
    long acc = 0;                                                                        // накопитель, чтобы цикл не выбросили
    for (var i = 0; i < 1000; i++)                                                       // 1000 разборов
    {
        "sensor=42"u8.CopyTo(line);                                                      // копируем текст в буфер на стеке
        Utf8Parser.TryParse(line[7..9], out int v, out _);                               // разбираем число из буфера
        acc += v;                                                                        // результат в накопитель
    }
    var alloc = GC.GetAllocatedBytesForCurrentThread() - before;                         // сколько байт ушло в кучу
    if (acc == -1) Console.WriteLine("недостижимо");                                     // не даём оптимизатору выбросить цикл (без бокса)
    return alloc;                                                                        // результат замера
}

