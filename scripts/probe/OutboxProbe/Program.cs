// Стенд главы 7: почему «сохранить и отправить» — две операции, и как outbox делает их одной.
// Проверяем потерю события, доставку после «падения», отсутствие дублей и откат транзакции.

using Microsoft.Data.Sqlite;                                  // локальная база: транзакции как в проде

var dir = Path.Combine(AppContext.BaseDirectory, "data");      // папка для файла базы
Directory.CreateDirectory(dir);                                // создаём при первом запуске
var dbFile = Path.Combine(dir, "shop.db");                     // файл базы
File.Delete(dbFile);                                           // чистый прогон: новая база каждый раз
var cs = $"Data Source={dbFile}";                              // строка подключения

var fails = 0;                                                 // счётчик расхождений
var total = 0;                                                 // счётчик проверок
var delivered = new List<string>();                            // «брокер»: что реально уехало

void Check(string name, bool ok, string got)                   // печать одной проверки
{
    total++;                                                   // ещё одна проверка
    Console.WriteLine((ok ? "ok     | " : "ПРОВАЛ | ") + name + " | " + got);   // строка отчёта
    if (!ok) fails++;                                          // расхождение считаем
}

void Init()                                                    // схема: заказы и таблица исходящих
{
    using var c = new SqliteConnection(cs);                    // соединение с файлом базы
    c.Open();                                                  // открываем
    using var cmd = c.CreateCommand();                         // команда на создание схемы
    cmd.CommandText = """
        CREATE TABLE orders (Id INTEGER PRIMARY KEY, Total REAL NOT NULL);
        CREATE TABLE outbox (Id INTEGER PRIMARY KEY AUTOINCREMENT, OrderId INTEGER NOT NULL,
                             Payload TEXT NOT NULL, Sent INTEGER NOT NULL DEFAULT 0);
        """;                                                   // две таблицы: бизнес-данные и очередь
    cmd.ExecuteNonQuery();                                     // выполняем
}

long Scalar(string sql)                                        // одно число из базы
{
    using var c = new SqliteConnection(cs);                    // соединение
    c.Open();                                                  // открываем
    using var cmd = c.CreateCommand();                         // команда
    cmd.CommandText = sql;                                     // запрос
    return Convert.ToInt64(cmd.ExecuteScalar());               // результат как число
}

void PlaceWithoutOutbox(int id, decimal total)                 // два независимых действия
{
    using var c = new SqliteConnection(cs);                    // соединение
    c.Open();                                                  // открываем
    using (var tx = c.BeginTransaction())                       // транзакция только на заказ
    {
        using var ins = c.CreateCommand();                     // команда вставки
        ins.Transaction = tx;                                  // в той же транзакции
        ins.CommandText = "INSERT INTO orders (Id, Total) VALUES ($id, $total)";   // сам заказ
        ins.Parameters.AddWithValue("$id", id);                // параметр: id
        ins.Parameters.AddWithValue("$total", total);          // параметр: сумма
        ins.ExecuteNonQuery();                                 // записали
        tx.Commit();                                           // коммит: заказ уже в базе
    }
    throw new Crash("процесс умер до отправки события");        // отправки ещё не было
    // bus.Publish(new OrderCreated(id));                      // второе действие — сюда выполнение не дошло
}

void PlaceWithOutbox(int id, decimal total)                    // одно действие вместо двух
{
    using var c = new SqliteConnection(cs);                    // соединение
    c.Open();                                                  // открываем
    using (var tx = c.BeginTransaction())                       // одна транзакция на всё
    {
        using var ins = c.CreateCommand();                     // вставка заказа
        ins.Transaction = tx;                                  // в той же транзакции
        ins.CommandText = "INSERT INTO orders (Id, Total) VALUES ($id, $total)";   // сам заказ
        ins.Parameters.AddWithValue("$id", id);                // параметр: id
        ins.Parameters.AddWithValue("$total", total);          // параметр: сумма
        ins.ExecuteNonQuery();                                 // записали

        using var box = c.CreateCommand();                     // вставка сообщения
        box.Transaction = tx;                                  // та же транзакция — атомарность
        box.CommandText = "INSERT INTO outbox (OrderId, Payload) VALUES ($id, $payload)";   // строка в outbox
        box.Parameters.AddWithValue("$id", id);                // к какому заказу
        box.Parameters.AddWithValue("$payload", $"{{\"orderId\":{id}}}");                  // тело сообщения
        box.ExecuteNonQuery();                                 // записали вместе с заказом
        tx.Commit();                                           // коммит: либо оба, либо ничего
    }
    throw new Crash("процесс умер до отправки события");        // отправки не было — но событие в базе
}

void Worker(string name)                                       // воркер: забирает неотправленное
{
    using var c = new SqliteConnection(cs);                    // соединение
    c.Open();                                                  // открываем
    var pending = new List<(long Id, string Payload)>();       // что взяли в работу
    using (var sel = c.CreateCommand())                        // выборка неотправленных
    {
        sel.CommandText = "SELECT Id, Payload FROM outbox WHERE Sent = 0 ORDER BY Id";   // по порядку
        using var r = sel.ExecuteReader();                     // читаем
        while (r.Read()) pending.Add((r.GetInt64(0), r.GetString(1)));   // складываем в список
    }
    foreach (var (msgId, payload) in pending)                  // каждое сообщение
    {
        delivered.Add(payload);                                // «отправили» в брокер (в стенде — список)
        using var upd = c.CreateCommand();                     // отметка об отправке
        upd.CommandText = "UPDATE outbox SET Sent = 1 WHERE Id = $id";   // чтобы не отправить второй раз
        upd.Parameters.AddWithValue("$id", msgId);             // какое сообщение
        upd.ExecuteNonQuery();                                 // отметили
    }
    Console.WriteLine($"  [{name}] взял в работу: {pending.Count}");   // что сделал воркер
}

Init();                                                        // создаём схему

// 1) без outbox: заказ записан, отправки не было — событие потеряно
try { PlaceWithoutOutbox(1, 100m); } catch (Crash e) { Console.WriteLine($"  [сбой] {e.Message}"); }
Check("без outbox событие потеряно", Scalar("SELECT COUNT(*) FROM orders") == 1 && delivered.Count == 0,
      $"заказов: {Scalar("SELECT COUNT(*) FROM orders")}, отправлено: {delivered.Count}");

// 2) с outbox: тот же сбой, но сообщение уже в таблице
try { PlaceWithOutbox(2, 200m); } catch (Crash e) { Console.WriteLine($"  [сбой] {e.Message}"); }
Check("с outbox сообщение переживает сбой",
      Scalar("SELECT COUNT(*) FROM outbox WHERE Sent = 0") == 1 && delivered.Count == 0,
      $"в очереди: {Scalar("SELECT COUNT(*) FROM outbox WHERE Sent = 0")}, отправлено: {delivered.Count}");

// 3) воркер после «перезапуска» доставляет то, что осталось
Worker("воркер №1");                                           // первый запуск
Check("воркер доставил сообщение", delivered.Count == 1 && Scalar("SELECT COUNT(*) FROM outbox WHERE Sent = 0") == 0,
      $"отправлено: {delivered.Count}, в очереди: {Scalar("SELECT COUNT(*) FROM outbox WHERE Sent = 0")}");

// 4) второй запуск не дублирует: отправленное помечено
Worker("воркер №2");                                           // второй запуск
Check("повторный запуск не даёт дублей", delivered.Count == 1 && delivered[0] == "{\"orderId\":2}",
      $"всего отправлено: {delivered.Count}");

// 5) откат транзакции: нет ни заказа, ни сообщения
using (var c = new SqliteConnection(cs))                        // соединение
{
    c.Open();                                                  // открываем
    using var tx = c.BeginTransaction();                        // транзакция
    using (var ins = c.CreateCommand())                         // заказ
    {
        ins.Transaction = tx;                                  // в транзакции
        ins.CommandText = "INSERT INTO orders (Id, Total) VALUES (3, 300)";   // третий заказ
        ins.ExecuteNonQuery();                                 // записали в транзакции
    }
    using (var box = c.CreateCommand())                         // сообщение
    {
        box.Transaction = tx;                                  // в той же транзакции
        box.CommandText = "INSERT INTO outbox (OrderId, Payload) VALUES (3, '{\"orderId\":3}')";   // строка outbox
        box.ExecuteNonQuery();                                 // записали в транзакции
    }
    tx.Rollback();                                             // откат: как будто бизнес-правило не прошло
}
Check("откат транзакции не оставляет следов",
      Scalar("SELECT COUNT(*) FROM orders") == 2 && Scalar("SELECT COUNT(*) FROM outbox") == 1,
      $"заказов: {Scalar("SELECT COUNT(*) FROM orders")}, строк outbox: {Scalar("SELECT COUNT(*) FROM outbox")}");

Console.WriteLine($"\nПроверок: {total}, расхождений: {fails}");   // итог
return fails == 0 ? 0 : 1;                                      // код возврата стенда

// «Сбой процесса» между двумя действиями — та самая дыра.
sealed class Crash(string where) : Exception(where);            // своё исключение вместо падения процесса
