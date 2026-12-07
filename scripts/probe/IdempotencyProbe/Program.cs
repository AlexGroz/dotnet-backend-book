// Стенд главы 5: повторная доставка и три способа её пережить.
// Реальная база (SQLite): без ключа, с ключом, «проверить и записать», уникальный индекс, upsert.

using Microsoft.Data.Sqlite;                                   // локальная база с транзакциями

var dir = Path.Combine(AppContext.BaseDirectory, "data");       // папка для файла базы
Directory.CreateDirectory(dir);                                 // создаём при первом запуске
var dbFile = Path.Combine(dir, "idem.db");                      // файл базы
File.Delete(dbFile);                                            // чистый прогон
var cs = $"Data Source={dbFile}";                               // строка подключения

var fails = 0;                                                  // счётчик расхождений
var total = 0;                                                  // счётчик проверок

void Check(string name, bool ok, string got)                    // печать одной проверки
{
    total++;                                                    // ещё одна проверка
    Console.WriteLine((ok ? "ok     | " : "ПРОВАЛ | ") + name + " | " + got);   // строка отчёта
    if (!ok) fails++;                                           // расхождение считаем
}

void Init()                                                     // схема стенда
{
    using var c = new SqliteConnection(cs);                     // соединение
    c.Open();                                                   // открываем
    using var cmd = c.CreateCommand();                          // команда создания схемы
    // схема: журнал списаний, ключи, «мягкая» таблица и баланс
    cmd.CommandText = """
        CREATE TABLE ledger (Id INTEGER PRIMARY KEY AUTOINCREMENT, Account TEXT NOT NULL, Amount REAL NOT NULL);
        CREATE TABLE processed (Key TEXT PRIMARY KEY, Result TEXT NOT NULL);
        CREATE TABLE seen_soft (Key TEXT, Result TEXT);
        CREATE TABLE balance (Account TEXT PRIMARY KEY, Amount REAL NOT NULL);
        """;                                                    // журнал, ключи, «мягкая» таблица, баланс
    cmd.ExecuteNonQuery();                                      // выполняем
}

long Scalar(string sql)                                          // одно число из базы
{
    using var c = new SqliteConnection(cs);                      // соединение
    c.Open();                                                    // открываем
    using var cmd = c.CreateCommand();                           // команда
    cmd.CommandText = sql;                                       // запрос
    return Convert.ToInt64(cmd.ExecuteScalar());                 // результат
}

// 1) обработчик без дедупликации: каждый вызов списывает деньги
void HandleWithoutKey(string account, decimal amount)
{
    using var c = new SqliteConnection(cs);                      // соединение
    c.Open();                                                    // открываем
    using var cmd = c.CreateCommand();                           // команда
    cmd.CommandText = "INSERT INTO ledger (Account, Amount) VALUES ($a, $v)";   // списание
    cmd.Parameters.AddWithValue("$a", account);                  // счёт
    cmd.Parameters.AddWithValue("$v", amount);                   // сумма
    cmd.ExecuteNonQuery();                                       // записали
}

// 2) обработчик с ключом: ключ и эффект — в одной транзакции
string HandleWithKey(string key, string account, decimal amount)
{
    using var c = new SqliteConnection(cs);                      // соединение
    c.Open();                                                    // открываем
    using var tx = c.BeginTransaction();                         // одна транзакция на ключ и эффект
    using var ins = c.CreateCommand();                           // пробуем занять ключ
    ins.Transaction = tx;                                        // в транзакции
    ins.CommandText = "INSERT OR IGNORE INTO processed (Key, Result) VALUES ($k, 'ok')";   // ключ уникален
    ins.Parameters.AddWithValue("$k", key);                      // сам ключ
    var inserted = ins.ExecuteNonQuery();                        // 1 — ключ наш, 0 — уже был
    if (inserted == 0)                                           // повтор: эффекта не делаем
    {
        tx.Commit();                                             // фиксируем (изменений нет)
        return "уже обработано";                                 // ответ потребителю
    }
    using var pay = c.CreateCommand();                            // эффект обработки
    pay.Transaction = tx;                                        // в этой же транзакции
    pay.CommandText = "INSERT INTO ledger (Account, Amount) VALUES ($a, $v)";   // списание
    pay.Parameters.AddWithValue("$a", account);                   // счёт
    pay.Parameters.AddWithValue("$v", amount);                    // сумма
    pay.ExecuteNonQuery();                                        // записали
    tx.Commit();                                                  // ключ и эффект вместе
    return "обработано";                                          // ответ потребителю
}

// 3) «проверить, потом записать»: проверка и запись — разные операции
bool Seen(string key)                                             // прочитать: видели ли ключ
{
    using var c = new SqliteConnection(cs);                       // соединение
    c.Open();                                                     // открываем
    using var check = c.CreateCommand();                          // запрос на чтение
    check.CommandText = "SELECT COUNT(*) FROM seen_soft WHERE Key = $k";   // без уникального индекса
    check.Parameters.AddWithValue("$k", key);                     // ключ
    return Convert.ToInt64(check.ExecuteScalar()) > 0;            // true — уже видели
}

void MarkSeen(string key)                                         // записать: отметить ключ
{
    using var c = new SqliteConnection(cs);                       // соединение
    c.Open();                                                     // открываем
    using var ins = c.CreateCommand();                            // вставка ключа
    ins.CommandText = "INSERT INTO seen_soft (Key, Result) VALUES ($k, 'ok')";   // обычная вставка
    ins.Parameters.AddWithValue("$k", key);                       // ключ
    ins.ExecuteNonQuery();                                        // записали
}

void Pay(string account, decimal amount)                          // эффект обработки
{
    using var c = new SqliteConnection(cs);                       // соединение
    c.Open();                                                     // открываем
    using var pay = c.CreateCommand();                            // списание
    pay.CommandText = "INSERT INTO ledger (Account, Amount) VALUES ($a, $v)";   // запись в журнал
    pay.Parameters.AddWithValue("$a", account);                   // счёт
    pay.Parameters.AddWithValue("$v", amount);                    // сумма
    pay.ExecuteNonQuery();                                        // записали
}

Init();                                                           // создаём схему

// 1) без дедупликации: две доставки одного сообщения списывают дважды
HandleWithoutKey("acc-1", 100m);                                  // первая доставка
HandleWithoutKey("acc-1", 100m);                                  // повторная доставка того же сообщения
Check("без ключа повтор списывает дважды", Scalar("SELECT COUNT(*) FROM ledger") == 2,
      "записей в журнале: " + Scalar("SELECT COUNT(*) FROM ledger"));

// 2) с ключом: второй раз — «уже обработано», эффект один
var first = HandleWithKey("msg-1", "acc-2", 100m);                 // первая доставка
var second = HandleWithKey("msg-1", "acc-2", 100m);                // повторная доставка
Check("с ключом эффект один", first == "обработано" && second == "уже обработано"
      && Scalar("SELECT COUNT(*) FROM ledger WHERE Account = 'acc-2'") == 1,
      $"первый: {first}, второй: {second}, записей: {Scalar("SELECT COUNT(*) FROM ledger WHERE Account = 'acc-2'")}");

// 3) «проверить, потом записать»: оба процесса прочитали «нет» до того, как кто-то записал
var seen1 = Seen("msg-2");                                        // «процесс 1» прочитал: ключа нет
var seen2 = Seen("msg-2");                                        // «процесс 2» прочитал то же самое
if (!seen1) { MarkSeen("msg-2"); Pay("acc-3", 100m); }             // процесс 1: отметил и списал
if (!seen2) { MarkSeen("msg-2"); Pay("acc-3", 100m); }             // процесс 2: тоже отметил и списал
Check("проверить-и-записать даёт дубль",
      Scalar("SELECT COUNT(*) FROM ledger WHERE Account = 'acc-3'") == 2,   // эффект применился дважды
      $"записей: {Scalar("SELECT COUNT(*) FROM ledger WHERE Account = 'acc-3'")}");

// 4) уникальный индекс: второй «занимающий ключ» получает ошибку базы
var caught = "нет ошибки";                                         // что увидели
try
{
    using var c = new SqliteConnection(cs);                        // отдельное соединение
    c.Open();                                                      // открываем
    using var cmd = c.CreateCommand();                             // вставляем тот же ключ ещё раз
    cmd.CommandText = "INSERT INTO processed (Key, Result) VALUES ('msg-1', 'ok')";   // ключ уже занят
    cmd.ExecuteNonQuery();                                         // ожидаем ошибку уникальности
}
catch (SqliteException)                                             // база не даст дубль ключа
{
    caught = "SQLITE_CONSTRAINT_UNIQUE";                            // код ошибки
}
Check("уникальный индекс ловит повторную вставку ключа", caught == "SQLITE_CONSTRAINT_UNIQUE", caught);

// 5) set-семантика: повтор ничего не прибавляет
void Upsert(string account, decimal amount)                        // «установить», а не «прибавить»
{
    using var c = new SqliteConnection(cs);                        // соединение
    c.Open();                                                      // открываем
    using var cmd = c.CreateCommand();                             // команда upsert
    // upsert: вставить или перезаписать значение
    cmd.CommandText = """
        INSERT INTO balance (Account, Amount) VALUES ($a, $v)
        ON CONFLICT(Account) DO UPDATE SET Amount = excluded.Amount
        """;                                                       // значение перезаписывается
    cmd.Parameters.AddWithValue("$a", account);                    // счёт
    cmd.Parameters.AddWithValue("$v", amount);                     // сумма
    cmd.ExecuteNonQuery();                                         // выполняем
}

Upsert("acc-4", 100m);                                             // первая доставка
Upsert("acc-4", 100m);                                             // повторная доставка
Check("upsert не меняет результат при повторе",
      Scalar("SELECT CAST(Amount * 100 AS INTEGER) FROM balance WHERE Account = 'acc-4'") == 10000,
      "баланс в копейках: " + Scalar("SELECT CAST(Amount * 100 AS INTEGER) FROM balance WHERE Account = 'acc-4'"));

Console.WriteLine($"\nПроверок: {total}, расхождений: {fails}");   // итог
return fails == 0 ? 0 : 1;                                         // код возврата стенда
