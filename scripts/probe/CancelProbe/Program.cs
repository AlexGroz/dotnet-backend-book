// Стенд главы 24 «Подключение к БД из .NET: ADO.NET и пул соединений».
//
// Вопросы, на которые отвечает прогон (а не память):
//   1. Что делает CancellationToken с выполняющимся запросом (и за сколько он его прерывает).
//   2. Что происходит с транзакцией после отмены запроса.
//   3. Что делает обрыв соединения (pg_terminate_backend) с незафиксированной транзакцией.
//   4. Как выглядит idle in transaction и держит ли он блокировки.
//   5. Что делает idle_in_transaction_session_timeout.

using System.Diagnostics;
using Npgsql;

var cs = args.Length > 0 ? args[0]                                                 // строка подключения из run.sh
    : "Host=localhost;Port=55433;Username=postgres;Password=secret;Database=probe"; // значение по умолчанию

var failures = 0;                                                                  // счётчик расхождений
var checks = 0;                                                                    // счётчик проверок

void Check(string name, bool ok, string details)                                   // печать одной проверки
{
    Console.WriteLine((ok ? "ok    " : "ПРОВАЛ") + " | " + name + " | " + details); // строка результата
    checks++;                                                                      // ещё одна проверка
    if (!ok) failures++;                                                           // расхождение запоминаем
}

string WithApp(string app) =>                                                     // та же строка, но со своим Application Name
    new NpgsqlConnectionStringBuilder(cs) { ApplicationName = app }.ConnectionString;

static string Describe(Exception ex)                                               // тип исключения и SQLSTATE
{
    var text = ex.GetType().Name;                                                  // например PostgresException
    if (ex is PostgresException pe) text += " " + pe.SqlState;                      // 25P02, 57014 и т. п.
    if (ex.InnerException is PostgresException ipe) text += " -> " + ipe.SqlState;  // код может прийти внутри
    return text;
}

// --- Подготовка: таблица и одна строка ---
await using var admin = new NpgsqlConnection(WithApp("admin"));                    // отдельное соединение-наблюдатель
await admin.OpenAsync();                                                           // открыли
await using (var setup = new NpgsqlCommand(
    "DROP TABLE IF EXISTS t; CREATE TABLE t(id int PRIMARY KEY, v int NOT NULL); INSERT INTO t VALUES (100, 0)", admin))
{
    await setup.ExecuteNonQueryAsync();                                            // создали таблицу и строку
}

// --- 1. Отмена токеном: SELECT pg_sleep(5) с отменой через 300 мс ---
var sw = Stopwatch.StartNew();                                                     // время до отмены
var cancelled = "";                                                                // чем закончилось ожидание
await using (var conn = new NpgsqlConnection(WithApp("cancelprobe")))               // соединение приложения
{
    await conn.OpenAsync();                                                        // открыли
    using var cts = new CancellationTokenSource(300);                              // отмена через 300 мс
    try
    {
        await using var cmd = new NpgsqlCommand("SELECT pg_sleep(5)", conn);        // запрос, который спит 5 секунд
        await cmd.ExecuteScalarAsync(cts.Token);                                   // отменяем ожидание токеном
        cancelled = "исключения не было";                                          // сюда попадать не должны
    }
    catch (Exception ex)
    {
        cancelled = Describe(ex);                                                  // что именно бросил Npgsql
    }
    sw.Stop();                                                                     // замер закончен
    await using var state = new NpgsqlCommand(
        "SELECT state FROM pg_stat_activity WHERE application_name = 'cancelprobe' AND pid <> pg_backend_pid()", admin);
    var serverState = (string?)await state.ExecuteScalarAsync() ?? "нет строки";    // состояние backend после отмены
    Check("отмена токеном прерывает ожидание запроса", sw.ElapsedMilliseconds < 2000,   // pg_sleep был 5000 мс
        $"{cancelled}, {sw.ElapsedMilliseconds} мс");
    Check("после отмены backend свободен", serverState == "idle", serverState);     // idle, а не active
}


// --- 2. Отмена внутри транзакции: транзакция становится aborted ---
var cancelledInTx = "";                                                            // что бросила отмена
var abortedState = "";                                                             // SQLSTATE следующей команды
await using (var conn = new NpgsqlConnection(WithApp("txcancel")))                  // соединение приложения
{
    await conn.OpenAsync();                                                        // открыли
    await using (var begin = new NpgsqlCommand("BEGIN", conn)) await begin.ExecuteNonQueryAsync();   // начали транзакцию
    await using (var ins = new NpgsqlCommand("INSERT INTO t(id, v) VALUES (1, 0)", conn)) await ins.ExecuteNonQueryAsync();   // вставили строку
    using var cts = new CancellationTokenSource(300);                              // отмена через 300 мс
    try
    {
        await using var sleep = new NpgsqlCommand("SELECT pg_sleep(5)", conn);      // долгий запрос в транзакции
        await sleep.ExecuteScalarAsync(cts.Token);                                 // отменяем его
        cancelledInTx = "исключения не было";                                      // сюда попадать не должны
    }
    catch (Exception ex)
    {
        cancelledInTx = Describe(ex);                                              // что бросил Npgsql
    }
    try
    {
        await using var next = new NpgsqlCommand("SELECT 1", conn);                 // следующая команда в той же транзакции
        await next.ExecuteScalarAsync();                                           // должна упасть
        abortedState = "исключения не было";                                       // сюда попадать не должны
    }
    catch (Exception ex)
    {
        abortedState = Describe(ex);                                               // ожидаем 25P02
    }
    await using var rb = new NpgsqlCommand("ROLLBACK", conn);                       // откатываем транзакцию
    await rb.ExecuteNonQueryAsync();                                                // выполняем откат
}
await using (var count = new NpgsqlCommand("SELECT count(*) FROM t WHERE id = 1", admin))
{
    var rows = (long)(await count.ExecuteScalarAsync() ?? -1L);                     // строка id = 1 не должна остаться
    Check("отмена внутри транзакции приходит как 57014 или отмена", cancelledInTx.Contains("57014") || cancelledInTx.Contains("Canceled"), cancelledInTx);
    Check("после отмены транзакция не принимает команды", abortedState.Contains("25P02"), abortedState);
    Check("незафиксированная строка не попала в базу", rows == 0, $"строк с id = 1: {rows}");
}

// --- 3. Обрыв соединения сервером: pg_terminate_backend во время транзакции ---
var killed = "";                                                                   // что увидел клиент после обрыва
await using (var conn = new NpgsqlConnection(WithApp("killme")))                    // соединение, которое оборвут
{
    await conn.OpenAsync();                                                        // открыли
    await using (var begin = new NpgsqlCommand("BEGIN", conn)) await begin.ExecuteNonQueryAsync();   // начали транзакцию
    await using (var ins = new NpgsqlCommand("INSERT INTO t(id, v) VALUES (2, 0)", conn)) await ins.ExecuteNonQueryAsync();   // вставили строку
    await using (var kill = new NpgsqlCommand(
        "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = 'killme' AND pid <> pg_backend_pid()", admin))
    {
        await kill.ExecuteScalarAsync();                                           // обрываем соединение со стороны сервера
    }
    await Task.Delay(200);                                                         // даём клиенту увидеть обрыв
    try
    {
        await using var next = new NpgsqlCommand("SELECT 1", conn);                 // следующая команда на оборванном соединении
        await next.ExecuteScalarAsync();                                           // должна упасть
        killed = "исключения не было";                                             // сюда попадать не должны
    }
    catch (Exception ex)
    {
        killed = Describe(ex);                                                     // что бросил Npgsql
    }
}
await using (var count = new NpgsqlCommand("SELECT count(*) FROM t WHERE id = 2", admin))
{
    var rows = (long)(await count.ExecuteScalarAsync() ?? -1L);                     // незафиксированная строка откатилась
    Check("обрыв соединения виден клиенту как ошибка", !killed.Contains("исключения не было"), killed);
    Check("после обрыва соединения строка не попала в базу", rows == 0, $"строк с id = 2: {rows}");
}


// --- 4. idle in transaction: состояние и блокировка строки ---
await using var holder = new NpgsqlConnection(WithApp("holder"));                   // соединение, которое «зависнет» в транзакции
await holder.OpenAsync();                                                          // открыли
await using (var begin = new NpgsqlCommand("BEGIN", holder)) await begin.ExecuteNonQueryAsync();   // начали транзакцию
await using (var upd = new NpgsqlCommand("UPDATE t SET v = v + 1 WHERE id = 100", holder)) await upd.ExecuteNonQueryAsync();   // взяли блокировку строки
await using (var st = new NpgsqlCommand(
    "SELECT state FROM pg_stat_activity WHERE application_name = 'holder' AND pid <> pg_backend_pid()", admin))
{
    var state = (string?)await st.ExecuteScalarAsync() ?? "нет строки";             // как это выглядит для сервера
    Check("незакрытая транзакция видна как idle in transaction", state == "idle in transaction", state);
}

await using var blocked = new NpgsqlConnection(WithApp("blocked"));                 // второй писатель
await blocked.OpenAsync();                                                         // открыли
using var blockedCts = new CancellationTokenSource(2500);                          // ему тоже дадим отмену
var blockedTask = Task.Run(async () =>                                             // запускаем обновление той же строки
{
    try
    {
        await using var upd2 = new NpgsqlCommand("UPDATE t SET v = v + 99 WHERE id = 100", blocked);   // та же строка
        await upd2.ExecuteNonQueryAsync(blockedCts.Token);                         // ждёт блокировку
        return "завершилось";
    }
    catch (Exception ex)
    {
        return Describe(ex);                                                       // чем закончилось ожидание
    }
});
await Task.Delay(500);                                                             // даём второму запросу встать в ожидание
await using (var wait = new NpgsqlCommand(
    "SELECT coalesce(wait_event_type, 'нет') FROM pg_stat_activity WHERE application_name = 'blocked' AND pid <> pg_backend_pid()", admin))
{
    var waitType = (string?)await wait.ExecuteScalarAsync() ?? "нет строки";        // на чём именно он ждёт
    Check("второй писатель ждёт блокировку строки", waitType == "Lock", waitType);
}
await using (var locks = new NpgsqlCommand("SELECT count(*) FROM pg_locks WHERE NOT granted", admin))
{
    var notGranted = (long)(await locks.ExecuteScalarAsync() ?? -1L);               // невыданные блокировки
    Check("в pg_locks есть невыданные блокировки", notGranted >= 1, $"не выдано: {notGranted}");
}
await using (var rb = new NpgsqlCommand("ROLLBACK", holder)) await rb.ExecuteNonQueryAsync();   // отпускаем блокировку
await blockedTask;                                                                 // второй писатель дождался

// --- 5. idle_in_transaction_session_timeout рвёт «зависшую» транзакцию ---
var timeoutError = "";                                                             // что увидит клиент после таймаута
await using (var conn = new NpgsqlConnection(WithApp("idletimeout")))                // соединение с таймаутом
{
    await conn.OpenAsync();                                                        // открыли
    await using (var set = new NpgsqlCommand("SET idle_in_transaction_session_timeout = 500", conn)) await set.ExecuteNonQueryAsync();   // таймаут 500 мс
    await using (var begin = new NpgsqlCommand("BEGIN", conn)) await begin.ExecuteNonQueryAsync();   // начали транзакцию
    await using (var one = new NpgsqlCommand("SELECT 1", conn)) await one.ExecuteScalarAsync();      // что-то выполнили
    await Task.Delay(1500);                                                        // и «забыли» про транзакцию дольше таймаута
    try
    {
        await using var after = new NpgsqlCommand("SELECT 1", conn);                // следующая команда
        await after.ExecuteScalarAsync();                                          // сессия уже должна быть оборвана
        timeoutError = "исключения не было";                                        // сюда попадать не должны
    }
    catch (Exception ex)
    {
        timeoutError = Describe(ex);                                               // ожидаем 25P03
    }
}
Check("idle_in_transaction_session_timeout рвёт сессию", timeoutError.Contains("25P03"), timeoutError);

Console.WriteLine($"Проверок: {checks}, расхождений: {failures}");                  // итог прогона
return failures == 0 ? 0 : 1;

