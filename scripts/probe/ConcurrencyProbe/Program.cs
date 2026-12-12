// Стенд главы 25: что именно ловит оптимистичная блокировка в EF Core и как выглядит пессимистичная.
// Прогон на настоящей базе SQLite: потерянное обновление без токена версии, конфликт с токеном,
// разбор конфликта через GetDatabaseValuesAsync, отсутствие FOR UPDATE и поведение BEGIN IMMEDIATE.

using Microsoft.Data.Sqlite;                                 // ADO.NET: SqliteConnection, SqliteException
using Microsoft.EntityFrameworkCore;                         // EF Core: DbContext, SaveChanges, GetDatabaseValuesAsync

var dir = Path.Combine(AppContext.BaseDirectory, "data");    // папка под файл базы рядом с бинарником
Directory.CreateDirectory(dir);                              // создаём её при первом запуске
var dbFile = Path.Combine(dir, "concurrency.db");            // файл базы
if (File.Exists(dbFile)) File.Delete(dbFile);                // каждый прогон начинаем с чистой базы

var cs = $"Data Source={dbFile}";                            // строка подключения первого «пользователя»
var cs2 = $"Data Source={dbFile};Default Timeout=1";         // второй ждёт чужой замок максимум 1 секунду

var fail = 0;                                                // сколько проверок не сошлось
var total = 0;                                               // сколько проверок всего
void Check(string name, bool ok, string got)                 // печать и учёт одной проверки
{
    total++;                                                 // ещё одна проверка
    Console.WriteLine((ok ? "ok     | " : "ПРОВАЛ | ") + name + " | " + got); // строка отчёта
    if (!ok) fail++;                                         // расхождение попадёт в код возврата
}

var log = new List<string>();                                // сюда складываем SQL, который отправил EF

DbContextOptions<ShopDb> Opts() => new DbContextOptionsBuilder<ShopDb>()
    .UseSqlite(cs)                                           // провайдер SQLite, та же строка подключения
    .LogTo(line => { if (line.Contains("UPDATE ")) log.Add(line); }) // перехватываем каждый UPDATE
    .Options;                                                // готовые опции

DbContextOptions<PlainDb> OptsPlain() => new DbContextOptionsBuilder<PlainDb>()
    .UseSqlite(cs)                                           // тот же файл базы, но модель без токена
    .Options;                                                // логировать здесь нечего — SQL и так виден

using (var db = new ShopDb(Opts()))                          // контекст с токеном версии
{
    await db.Database.EnsureCreatedAsync();                  // создаём таблицу Accounts, если её нет
    db.Accounts.Add(new Account { Id = 1, Balance = 100, Version = 0 }); // счёт: 100 рублей, версия 0
    await db.SaveChangesAsync();                             // INSERT
}

// ---- Сценарий 1: две «сессии» читают один счёт и обе пишут, токена версии нет -------------
await using (var one = new PlainDb(OptsPlain()))             // «пользователь» №1
await using (var two = new PlainDb(OptsPlain()))             // «пользователь» №2
{
    var a = await one.Accounts.SingleAsync(x => x.Id == 1);   // первый читает Balance = 100
    var b = await two.Accounts.SingleAsync(x => x.Id == 1);   // второй читает тот же Balance = 100
    a.Balance += 10;                                         // первый кладёт 10 → 110 в памяти
    b.Balance += 10;                                         // второй тоже кладёт 10 → 110 в памяти
    await one.SaveChangesAsync();                            // UPDATE ... SET Balance = 110
    await two.SaveChangesAsync();                            // UPDATE ... SET Balance = 110 поверх
}
var afterLost = await ReadBalance();                         // что реально лежит в базе
Check("без токена одно изменение теряется", afterLost == 110, $"баланс {afterLost}, а ожидалось 120");

// ---- Сценарий 2: тот же сценарий, но Version объявлен токеном (оптимистичная блокировка) ---
await Reset();                                               // возвращаем 100 / версия 0
log.Clear();                                                 // очищаем перехваченный SQL
Exception? conflict = null;                                  // сюда попадёт исключение конфликта
await using (var one = new ShopDb(Opts()))                   // «пользователь» №1, токен включён
await using (var two = new ShopDb(Opts()))                   // «пользователь» №2, токен включён
{
    var a = await one.Accounts.SingleAsync(x => x.Id == 1);   // Version = 0
    var b = await two.Accounts.SingleAsync(x => x.Id == 1);   // Version = 0
    a.Balance += 10;                                         // первое изменение
    a.Version++;                                             // int-токен двигает само приложение
    await one.SaveChangesAsync();                            // UPDATE ... WHERE Id = 1 AND Version = 0
    b.Balance += 10;                                         // второе изменение
    b.Version++;                                             // тоже до Version = 1
    try { await two.SaveChangesAsync(); }                    // UPDATE ... WHERE Id = 1 AND Version = 0
    catch (DbUpdateConcurrencyException ex) { conflict = ex; } // строки с Version = 0 уже нет
}
Check("с токеном второй писатель получает конфликт",
    conflict is DbUpdateConcurrencyException, conflict?.GetType().Name ?? "исключения не было");
var afterConflict = await ReadBalance();                     // база должна остаться на 110
Check("конфликт не тронул данные", afterConflict == 110, $"баланс {afterConflict}");

// ---- Сценарий 3: как выглядит UPDATE на уровне SQL --------------------------------------
var updateSql = log.FirstOrDefault(l => l.Contains("UPDATE \"Accounts\"")) ?? ""; // первый UPDATE
Check("в UPDATE есть проверка версии",
    updateSql.Contains("AND \"Version\" = @"),
    updateSql.Length > 0 ? "WHERE \"Id\" = @p AND \"Version\" = @p" : "UPDATE не перехвачен");

// ---- Сценарий 4: конфликт разрешают, «поверив» базе и применив своё изменение -------------
await Reset();                                               // снова 100 / версия 0
await using (var one = new ShopDb(Opts()))                   // первый писатель
await using (var two = new ShopDb(Opts()))                   // второй писатель
{
    var a = await one.Accounts.SingleAsync(x => x.Id == 1);   // Version = 0
    var b = await two.Accounts.SingleAsync(x => x.Id == 1);   // Version = 0
    a.Balance += 10;                                         // первое изменение
    a.Version++;                                             // версия станет 1
    await one.SaveChangesAsync();                            // в базе 110 / версия 1
    b.Balance += 10;                                         // намерение второго: +10
    b.Version++;                                             // версия тоже 1
    try { await two.SaveChangesAsync(); }                    // конфликт: в базе уже версия 1
    catch (DbUpdateConcurrencyException ex)                  // ловим и разрешаем
    {
        var entry = ex.Entries.Single();                     // строка, на которой всё сломалось
        var fresh = await entry.GetDatabaseValuesAsync();    // что сейчас в базе
        var freshBalance = fresh!.GetValue<int>(nameof(Account.Balance)); // 110
        var freshVersion = fresh.GetValue<int>(nameof(Account.Version));  // 1
        entry.OriginalValues.SetValues(fresh);               // «поверили» базе: исходное = актуальное
        entry.CurrentValues[nameof(Account.Balance)] = freshBalance + 10; // наше: 110 + 10
        entry.CurrentValues[nameof(Account.Version)] = freshVersion + 1;  // новая версия: 2
        await two.SaveChangesAsync();                        // UPDATE ... WHERE Version = 1
    }
}
var afterMerge = await ReadBalance();                        // 120 — оба изменения на месте
Check("конфликт разрешается без потери обоих изменений", afterMerge == 120, $"баланс {afterMerge}");

// ---- Сценарий 5: ExecuteUpdate меняет строку мимо токена — конфликта никто не заметит ---
await Reset();                                               // снова 100 / версия 0
log.Clear();                                                 // очищаем перехваченный SQL
await using (var one = new ShopDb(Opts()))                   // писатель через SaveChanges
await using (var two = new ShopDb(Opts()))                   // писатель через ExecuteUpdate
{
    var a = await one.Accounts.SingleAsync(x => x.Id == 1);   // Version = 0
    a.Balance += 10;                                         // первое изменение
    a.Version++;                                             // версия станет 1
    await one.SaveChangesAsync();                            // в базе 110 / версия 1
    await two.Accounts.Where(x => x.Id == 1)                 // второй пишет «в обход» трекера
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Balance, x => x.Balance + 10)); // SET Balance = Balance + 10
}
var afterBulk = await ReadBalance();                         // 120: оба изменения применились
Check("ExecuteUpdate не замечает конфликт", afterBulk == 120, $"баланс {afterBulk}");
var bulkSql = log.LastOrDefault(l => l.Contains("UPDATE \"Accounts\"")) ?? ""; // UPDATE от ExecuteUpdate
Check("в ExecuteUpdate нет проверки версии", bulkSql.Length > 0 && !bulkSql.Contains("\"Version\""),
    bulkSql.Length > 0 ? "WHERE \"Id\" = 1 — без Version" : "UPDATE не перехвачен");

// ---- Сценарий 8: токен есть, но приложение его не двигает — защиты нет -------------------
await Reset();                                               // снова 100 / версия 0
await using (var one = new ShopDb(Opts()))                   // «пользователь» №1
await using (var two = new ShopDb(Opts()))                   // «пользователь» №2
{
    var a = await one.Accounts.SingleAsync(x => x.Id == 1);   // Version = 0
    var b = await two.Accounts.SingleAsync(x => x.Id == 1);   // Version = 0
    a.Balance += 10;                                         // изменение без Version++
    await one.SaveChangesAsync();                            // UPDATE ... WHERE Version = 0 прошёл
    b.Balance += 10;                                         // второе изменение тоже без Version++
    await two.SaveChangesAsync();                            // WHERE Version = 0 снова совпал
}
var afterForgot = await ReadBalance();                       // 110: второе изменение потеряно
Check("без Version++ токен не защищает", afterForgot == 110, $"баланс {afterForgot}, а ожидалось 120");

// ---- Сценарий 9: пессимистичная блокировка «в лоб» — SELECT ... FOR UPDATE -------------
Exception? forUpdate = null;                                 // ожидаем синтаксическую ошибку
await using (var db = new ShopDb(Opts()))                    // любой контекст
{
    try { await db.Database.ExecuteSqlRawAsync("SELECT \"Id\" FROM \"Accounts\" WHERE \"Id\" = 1 FOR UPDATE"); } // так пишут в PostgreSQL
    catch (Exception ex) { forUpdate = ex; }                 // SQLite такого синтаксиса не знает
}
Check("SQLite не поддерживает FOR UPDATE",
    forUpdate is SqliteException, forUpdate?.Message.Split('\n')[0] ?? "ошибки не было");

// ---- Сценарий 10: пессимистично по-другому — транзакция сразу берёт замок на запись ------
Exception? busy = null;                                      // ожидаем «database is locked»
await using (var conn1 = new SqliteConnection(cs))           // первое соединение
{
    await conn1.OpenAsync();                                 // открываем
    await using var tx = conn1.BeginTransaction(deferred: false); // BEGIN IMMEDIATE: замок на запись сразу
    await using (var cmd = conn1.CreateCommand())            // команда внутри транзакции
    {
        cmd.Transaction = tx;                                // привязываем к транзакции
        cmd.CommandText = "UPDATE \"Accounts\" SET \"Balance\" = 1 WHERE \"Id\" = 1"; // пишем под замком
        await cmd.ExecuteNonQueryAsync();                    // замок на запись теперь у нас
    }
    await using (var conn2 = new SqliteConnection(cs2))      // второй писатель, таймаут 1 с
    {
        await conn2.OpenAsync();                             // открываем
        await using var cmd2 = conn2.CreateCommand();        // его команда
        cmd2.CommandText = "UPDATE \"Accounts\" SET \"Balance\" = 2 WHERE \"Id\" = 1"; // тот же ряд
        try { await cmd2.ExecuteNonQueryAsync(); }           // ждёт замок и не дожидается
        catch (Exception ex) { busy = ex; }                  // SQLITE_BUSY → SqliteException
    }
    await tx.RollbackAsync();                                // отпускаем замок, изменение откатано
}
Check("пессимистично второй писатель падает по таймауту",
    busy is SqliteException && busy.Message.Contains("locked"),
    busy?.Message.Split('\n')[0] ?? "ошибки не было");

Console.WriteLine($"\nвсего проверок: {total}, расхождений: {fail}"); // сводка
Environment.ExitCode = fail == 0 ? 0 : 1;                    // код возврата: 0 — всё сошлось

async Task<int> ReadBalance()                                // читаем баланс «в обход» модели
{
    await using var db = new PlainDb(OptsPlain());           // контекст без токена
    return (await db.Accounts.AsNoTracking().SingleAsync(x => x.Id == 1)).Balance; // текущий баланс
}

async Task Reset()                                           // вернуть счёт в исходное состояние
{
    await using var db = new PlainDb(OptsPlain());           // контекст без токена: сброс не должен падать
    await db.Database.ExecuteSqlRawAsync(
        "UPDATE \"Accounts\" SET \"Balance\" = 100, \"Version\" = 0 WHERE \"Id\" = 1"); // прямой SQL
}

class Account                                                // счёт в базе
{
    public int Id { get; set; }                              // ключ
    public int Balance { get; set; }                         // баланс; int, чтобы не возиться с деньгами
    public int Version { get; set; }                         // версия строки: её двигает приложение
}

class ShopDb : DbContext                                     // контекст «с оптимистичной блокировкой»
{
    public ShopDb(DbContextOptions<ShopDb> options) : base(options) { } // опции задаёт вызывающий
    public DbSet<Account> Accounts => Set<Account>();        // таблица Accounts
    protected override void OnModelCreating(ModelBuilder b) => // настройка модели
        b.Entity<Account>().Property(a => a.Version).IsConcurrencyToken(); // Version попадает в WHERE
}

class PlainDb : DbContext                                    // тот же счёт, но без токена версии
{
    public PlainDb(DbContextOptions<PlainDb> options) : base(options) { } // опции задаёт вызывающий
    public DbSet<Account> Accounts => Set<Account>();        // та же таблица Accounts
}
