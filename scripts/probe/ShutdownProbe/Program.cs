// Стенд главы 29 «Масштабирование и отказоустойчивость»: ShutdownTimeout против длительности транзакции.
//
// Вопросы, на которые отвечает прогон (а не память):
//   1. Что происходит с транзакцией, если ShutdownTimeout меньше её длительности (SIGTERM → таймаут → kill).
//   2. Что происходит, если ShutdownTimeout больше: хост дожидается работы и процесс выходит штатно.
//   3. Как это видно в базе: строка закоммичена или откатилась.
//
// Программа работает в двух режимах: «worker» — дочерний процесс с настоящим Generic Host и SIGTERM,
// и основной — который запускает воркеров, шлёт им SIGTERM и проверяет результат в базе.

using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

const int WorkMs = 4000;                          // сколько «длится транзакция» в воркере

if (args.Length > 0 && args[0] == "worker")       // дочерний режим: хост, который примет SIGTERM
{
    var shutdownSec = int.Parse(args[1]);         // ShutdownTimeout хоста, секунд
    var rowId = int.Parse(args[2]);               // какую строку пишет воркер
    var workerCs = args[3];                       // строка подключения к базе
    var builder = Host.CreateApplicationBuilder();                // консольный хост: ConsoleLifetime слушает SIGTERM
    builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(shutdownSec));   // тот самый таймаут
    builder.Services.AddSingleton(new WorkerOptions(workerCs, rowId, WorkMs));   // настройки воркера
    builder.Services.AddHostedService<LongTxWorker>();            // сам воркер с транзакцией
    builder.Logging.SetMinimumLevel(LogLevel.Warning);            // тише в выводе
    await builder.Build().RunAsync();                             // SIGTERM → штатная остановка → StopAsync воркера
    return 0;                                     // штатный выход
}

// --- основной режим ---
var cs = args.Length > 0 ? args[0]               // строка подключения из run.sh
    : "Host=localhost;Port=55434;Username=postgres;Password=secret;Database=probe";   // значение по умолчанию
var failures = 0;                                 // счётчик расхождений
var checks = 0;                                   // счётчик проверок

void Check(string name, bool ok, string details)  // печать одной проверки
{
    Console.WriteLine((ok ? "ok    " : "ПРОВАЛ") + " | " + name + " | " + details);   // строка результата
    checks++;                                     // ещё одна проверка
    if (!ok) failures++;                          // расхождение запоминаем
}

async Task<long> RowsAsync(int id)                // сколько строк с этим id в базе
{
    await using var conn = new NpgsqlConnection(cs);   // своё соединение
    await conn.OpenAsync();                       // открыли
    await using var cmd = new NpgsqlCommand("SELECT count(*) FROM shutdown_t WHERE id = @id", conn);   // запрос
    cmd.Parameters.AddWithValue("id", id);        // параметр
    return (long)(await cmd.ExecuteScalarAsync() ?? -1L);   // результат
}

// Таблица для проверки результата.
await using (var setup = new NpgsqlConnection(cs))
{
    await setup.OpenAsync();                      // открыли
    await using var cmd = new NpgsqlCommand("DROP TABLE IF EXISTS shutdown_t; CREATE TABLE shutdown_t(id int PRIMARY KEY)", setup);   // чистая таблица
    await cmd.ExecuteNonQueryAsync();             // создали
}

// Два случая: таймаут короче работы (1 с против 4 с) и таймаут длиннее работы (10 с против 4 с).
foreach (var (shutdownSec, rowId) in new[] { (1, 1), (10, 2) })
{
    var psi = new ProcessStartInfo(Environment.ProcessPath!)   // запускаем себя же как воркера
    {
        RedirectStandardOutput = true,            // вывод воркера забираем себе
        RedirectStandardError = true,             // и ошибки тоже
    };
    foreach (var a in new[] { "worker", shutdownSec.ToString(), rowId.ToString(), cs }) psi.ArgumentList.Add(a);   // аргументы режима worker
    using var worker = Process.Start(psi)!;       // дочерний процесс
    await Task.Delay(1000);                       // даём воркеру начать транзакцию и уйти в «долгую работу»

    var sw = Stopwatch.StartNew();                // замер от SIGTERM
    using (var kill = Process.Start("kill", new[] { "-TERM", worker.Id.ToString() })!)   // шлём SIGTERM, как оркестратор при выкатке
    {
        await kill.WaitForExitAsync();            // дождались отправки сигнала
    }
    await worker.WaitForExitAsync();              // ждём, пока воркер сам завершится (или его убьют)
    sw.Stop();                                    // сколько жил процесс после SIGTERM
    await Task.Delay(700);                        // серверу нужно заметить обрыв соединения и откатить транзакцию

    var rows = await RowsAsync(rowId);            // закоммичена ли строка
    if (shutdownSec == 1)
    {
        Check("таймаут короче работы: хост убивает процесс", sw.ElapsedMilliseconds < 2500,
            $"{sw.ElapsedMilliseconds} мс после SIGTERM, код выхода {worker.ExitCode}");
        Check("таймаут короче работы: транзакция откатилась", rows == 0, $"строк с id = {rowId}: {rows}");
    }
    else
    {
        Check("таймаут длиннее работы: хост дожидается воркера", sw.ElapsedMilliseconds >= 3000,
            $"{sw.ElapsedMilliseconds} мс после SIGTERM, код выхода {worker.ExitCode}");
        Check("таймаут длиннее работы: транзакция закоммичена", rows == 1, $"строк с id = {rowId}: {rows}");
    }
}


Console.WriteLine($"Проверок: {checks}, расхождений: {failures}");   // итог прогона
return failures == 0 ? 0 : 1;                     // код возврата

sealed record WorkerOptions(string ConnectionString, int RowId, int WorkMs);   // настройки воркера

sealed class LongTxWorker(WorkerOptions opt) : BackgroundService   // воркер: транзакция длиннее таймаута
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)   // вызывается хостом при старте
    {
        await using var conn = new NpgsqlConnection(opt.ConnectionString);         // соединение к базе
        await conn.OpenAsync();                                                    // открыли
        await using var tx = await conn.BeginTransactionAsync();                   // начали транзакцию
        await using (var ins = new NpgsqlCommand("INSERT INTO shutdown_t(id) VALUES (@id)", conn, tx))   // пишем строку
        {
            ins.Parameters.AddWithValue("id", opt.RowId);                          // какой id
            await ins.ExecuteNonQueryAsync();                                      // выполнили INSERT
        }
        await Task.Delay(opt.WorkMs);                                              // «долгая работа»: отмену не слушаем
        await tx.CommitAsync();                                                    // коммит — если процесс дожил до этой строки
    }
}

