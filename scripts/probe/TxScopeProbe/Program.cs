// Стенд главы 24 «Подключение к БД из .NET: ADO.NET и пул соединений».
//
// Проверяется ровно один факт — Ловушка 2 TransactionScope: внутри одного scope два
// соединения к ОДНОМУ серверу работают атомарно и откатываются вместе, а два соединения
// к РАЗНЫМ серверам требуют двухфазного коммита. В PostgreSQL он выключен по умолчанию
// (max_prepared_transactions = 0), поэтому scope падает с TransactionAbortedException.
//
// Два сервера — это два контейнера postgres:16 на одной docker-сети с именами server1
// и server2 (см. run.sh), поэтому строки подключения ниже буквально совпадают с главой.

using System.Transactions;
using Npgsql;

// Счётчик расхождений: в конце процесс завершится кодом 1, если что-то не сошлось
var failures = 0;

// Счётчик выполненных проверок: печатается в итоге, чтобы число в главе бралось из прогона
var checks = 0;

// Печать одной проверки: имя, совпало ли ожидание, что получилось
void Check(string name, bool ok, string details)
{
    Console.WriteLine((ok ? "ok    " : "ПРОВАЛ") + " | " + name + " | " + details);   // строка результата
    checks++;                                                                         // считаем выполненные проверки
    if (!ok) failures++;                                                              // расхождение копится в счётчик
}

// Строки подключения: те же, что в главе, — разные серверы, поэтому и пулы разные
const string cs1 = "Host=server1;Database=app;Username=postgres;Password=secret";      // сервер 1
const string cs2 = "Host=server2;Database=app;Username=postgres;Password=secret";      // сервер 2

// Выполнить команду на указанном сервере, без транзакции
async Task ExecAsync(string cs, string sql)
{
    await using var conn = new NpgsqlConnection(cs);                                   // соединение к нужному серверу
    await conn.OpenAsync();                                                            // взяли из пула
    await using var cmd = new NpgsqlCommand(sql, conn);                                // команда на этом соединении
    await cmd.ExecuteNonQueryAsync();                                                  // выполнили
}

// Прочитать одно значение (например, счётчик строк) с указанного сервера
async Task<string> ScalarAsync(string cs, string sql)
{
    await using var conn = new NpgsqlConnection(cs);                                   // отдельное соединение — вне scope
    await conn.OpenAsync();                                                            // открыли
    await using var cmd = new NpgsqlCommand(sql, conn);                                // команда чтения
    var value = await cmd.ExecuteScalarAsync();                                        // одно значение в ответ
    return value?.ToString() ?? "—";                                                   // приводим к строке для печати
}


// ---------- 0. Подготовка: одинаковая таблица на обоих серверах ----------
Console.WriteLine("== 0. Подготовка: таблица ledger на server1 и server2 ==");
const string createSql = "DROP TABLE IF EXISTS ledger; CREATE TABLE ledger (id int PRIMARY KEY)";  // чистая таблица
await ExecAsync(cs1, createSql);                                                       // готовим сервер 1
await ExecAsync(cs2, createSql);                                                       // готовим сервер 2
var maxPrepared = await ScalarAsync(cs1, "SHOW max_prepared_transactions");             // настройка двухфазного коммита
Check("max_prepared_transactions = 0 (двухфазный коммит выключен)",                     // ожидание: 0 в настройках сервера
    maxPrepared == "0",                                                                // сверяем со значением по умолчанию
    "SHOW max_prepared_transactions = " + maxPrepared);                                // что вернул сервер

// ---------- 1. Два соединения к ОДНОМУ серверу: атомарно ----------
Console.WriteLine("== 1. Два соединения к одному серверу в одном scope ==");
try
{
    using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))              // ambient-транзакция
    {
        await using var connA = new NpgsqlConnection(cs1);                             // первое соединение к server1
        await connA.OpenAsync();                                                       // присоединилось к ambient
        await using var cmdA = new NpgsqlCommand("INSERT INTO ledger VALUES (1)", connA);   // вставка №1
        await cmdA.ExecuteNonQueryAsync();                                             // выполнили

        await using var connB = new NpgsqlConnection(cs1);                             // второе соединение к тому же серверу
        await connB.OpenAsync();                                                       // тоже присоединилось к ambient
        await using var cmdB = new NpgsqlCommand("INSERT INTO ledger VALUES (2)", connB);   // вставка №2
        await cmdB.ExecuteNonQueryAsync();                                             // выполнили
                                                                                       // Complete() НЕ вызываем — будет откат
    }
}
catch (Exception ex)
{
    Console.WriteLine("   исключение: " + ex.GetType().Name + ": " + ex.Message);      // печатаем, если что-то пошло не так
}
var rowsAfterRollback = await ScalarAsync(cs1, "SELECT count(*) FROM ledger");          // сколько строк осталось на server1
Check("без Complete() откатились обе вставки",                                          // ожидание: откат атомарный
    rowsAfterRollback == "0",                                                          // ни одной строки
    "строк на server1: " + rowsAfterRollback);                                         // что получилось

// ---------- 2. Два соединения к РАЗНЫМ серверам: распределённая транзакция ----------
Console.WriteLine("== 2. Два разных сервера в одном scope ==");
Exception? twoServerEx = null;                                                          // сюда попадёт исключение
var throwStep = "—";                                                                    // на каком шаге оно возникло
try
{
    using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))   // одна ambient-транзакция
    {
        await using var conn1 = new NpgsqlConnection(cs1);                              // соединение к server1
        throwStep = "OpenAsync(server1)";                                                // запоминаем шаг
        await conn1.OpenAsync();                                                        // присоединилось к ambient
        await using var cmd1 = new NpgsqlCommand("INSERT INTO ledger VALUES (1)", conn1);   // вставка на server1
        throwStep = "ExecuteNonQuery(server1)";                                          // запоминаем шаг
        await cmd1.ExecuteNonQueryAsync();                                              // выполнили

        await using var conn2 = new NpgsqlConnection(cs2);                              // второе соединение — к server2
        throwStep = "OpenAsync(server2)";                                                // запоминаем шаг
        await conn2.OpenAsync();                                                        // ← здесь нужен two-phase commit
        await using var cmd2 = new NpgsqlCommand("INSERT INTO ledger VALUES (2)", conn2);   // сюда уже не дойдём
        await cmd2.ExecuteNonQueryAsync();                                              // выполнили бы
        throwStep = "Complete()";                                                        // запоминаем шаг
        scope.Complete();                                                                // и сюда тоже
    }
}
catch (Exception ex)
{
    twoServerEx = ex;                                                                    // запоминаем для проверок
}
// Внутреннее исключение — ответ самого PostgreSQL (SQLSTATE и текст)
var inner = twoServerEx?.InnerException as PostgresException;                            // PostgresException внутри
Console.WriteLine("   шаг: " + throwStep);                                              // где именно порвалось
Console.WriteLine("   " + (twoServerEx?.GetType().Name ?? "—") + ": " + (twoServerEx?.Message ?? "исключения не было"));
Console.WriteLine("   " + (inner is null ? "—" : "PostgresException: " + inner.SqlState + ": " + inner.MessageText));
Check("два разных сервера в одном scope → исключение",                                   // ожидание: scope не может быть атомарным
    twoServerEx is not null,                                                             // исключение было
    twoServerEx?.GetType().Name ?? "исключения не было");                                // что получилось
Check("это TransactionAbortedException",                                                 // ожидание: транзакция прервана
    twoServerEx is TransactionAbortedException,                                          // сверяем тип
    twoServerEx?.GetType().Name ?? "—");                                                 // что получилось
Check("внутри — PostgresException 55000 prepared transactions are disabled",              // ожидание: причина — выключенный 2PC
    inner?.SqlState == "55000",                                                          // SQLSTATE 55000 = object_not_in_prerequisite_state
    inner is null ? "внутреннего исключения нет" : inner.SqlState + ": " + inner.MessageText);
var rowsAfterAbort = await ScalarAsync(cs1, "SELECT count(*) FROM ledger");              // что осталось на server1
Check("после аварии на server1 нет строк",                                                // ожидание: полного коммита не было
    rowsAfterAbort == "0",                                                               // ни одной строки
    "строк на server1: " + rowsAfterAbort);                                              // что получилось

// Итог: код возврата 1 при любом расхождении — стенд годится как регрессионный тест
Console.WriteLine("Проверок: " + checks + ", расхождений: " + failures);                 // итоговая строка
return failures == 0 ? 0 : 1;                                                            // 0 — всё сошлось

