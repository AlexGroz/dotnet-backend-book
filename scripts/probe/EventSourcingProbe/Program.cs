// Стенд главы 8: поток событий вместо текущего состояния.
// Проверяем реплей, оптимистичную блокировку по версии, снапшот, проекцию и инвариант.

using System.Text.Json;                                   // JSONL-журнал и JSON-снапшоты

var dir = Path.Combine(AppContext.BaseDirectory, "data");  // папка для журнала и снапшота
Directory.CreateDirectory(dir);                            // создаём при первом запуске
var store = new EventStore(dir);                           // журнал: файл, в который только дописывают
var fails = 0;                                             // счётчик расхождений
var total = 0;                                             // счётчик проверок

// печать одной проверки
void Check(string name, bool ok, string got)
{
    total++;                                               // ещё одна проверка
    Console.WriteLine((ok ? "ok     | " : "ПРОВАЛ | ") + name + " | " + got);   // строка отчёта
    if (!ok) fails++;                                      // расхождение считаем
}

// 1) три события и реплей: состояние восстанавливается свёрткой
await store.Append("acc-1", expectedVersion: 0, new Event("Opened", 0m));         // открыли счёт, версия станет 1
await store.Append("acc-1", expectedVersion: 1, new Event("Deposited", 100m));    // +100, версия 2
await store.Append("acc-1", expectedVersion: 2, new Event("Deposited", 200m));    // +200, версия 3
var account = Account.Replay(await store.Read("acc-1"));                           // состояние из событий
Check("реплей трёх событий даёт баланс 300", account.Balance == 300m, "баланс: " + account.Balance);
Check("версия потока = числу событий", account.Version == 3, "версия: " + account.Version);

// 2) конкурентная запись: тот, кто читал версию 2, уже опоздал
var stale = await store.TryAppend("acc-1", expectedVersion: 2, new Event("Deposited", 50m));   // старая версия
Check("запись с устаревшей версией отклонена",
      !stale && (await store.Read("acc-1")).Count == 3,                                        // журнал не вырос
      "событий в потоке: " + (await store.Read("acc-1")).Count);

// 3) инвариант агрегата проверяется до записи: снять больше, чем есть, нельзя
var overdraft = await store.TryAppend("acc-1", expectedVersion: 3,                            // актуальная версия
    new Event("Withdrawn", -1000m),                                                           // сумма больше баланса (снятие отрицательное)
    guard: events => Account.Replay(events).Balance >= 1000m);                                 // проверка перед записью
Check("снятие больше баланса отклонено",
      !overdraft && (await store.Read("acc-1")).Count == 3,                                    // ничего не записали
      "событий в потоке: " + (await store.Read("acc-1")).Count);

// 4) снапшот: запоминаем состояние на версии 3 и добавляем два события
var snap = new Snapshot(account.Version, account.Balance);                                    // версия и баланс
store.SaveSnapshot("acc-1", snap);                                                            // снапшот в файл
await store.Append("acc-1", expectedVersion: 3, new Event("Deposited", 10m));                  // версия 4
await store.Append("acc-1", expectedVersion: 4, new Event("Withdrawn", -60m));                 // версия 5
var (fromSnap, applied) = await store.ReplayFromSnapshot("acc-1", snap);                        // снапшот + хвост
Check("снапшот сокращает реплей", applied == 2 && fromSnap.Balance == 250m,
      "применено событий: " + applied + ", баланс: " + fromSnap.Balance);

// 5) проекция (модель чтения) должна совпасть с реплеем
var projection = new Dictionary<string, decimal>();                                            // «таблица балансов»
foreach (var e in await store.Read("acc-1"))                                                   // идём по всем событиям
    projection["acc-1"] = projection.GetValueOrDefault("acc-1") + e.Amount;                    // накапливаем сумму
var full = Account.Replay(await store.Read("acc-1"));                                           // тот же результат реплеем
Check("проекция совпадает с реплеем", projection["acc-1"] == full.Balance,
      "проекция: " + projection["acc-1"] + ", реплей: " + full.Balance);

// итог: сколько событий в журнале и сколько он занимает
var all = await store.Read("acc-1");                                                            // весь поток
var size = new FileInfo(Path.Combine(dir, "events.jsonl")).Length;                              // размер журнала
Console.WriteLine($"\nсобытий в потоке: {all.Count}, размер журнала: {size} байт");
Console.WriteLine($"Проверок: {total}, расхождений: {fails}");
return fails == 0 ? 0 : 1;                                                                      // код возврата стенда

// ---------- модель ----------

record Event(string Type, decimal Amount);                                                // событие: тип и сумма

record Snapshot(long Version, decimal Balance);                                           // снапшот: версия и баланс

sealed class Account                                                                    // агрегат: состояние из событий
{
    public decimal Balance { get; private set; }                                          // текущее состояние
    public long Version { get; private set; }                                             // сколько событий применено

    public Account() { }                                                                  // пустое состояние
    public Account(Snapshot s) { Balance = s.Balance; Version = s.Version; }               // восстановление из снапшота

    public void Apply(Event e)                                                            // одно событие меняет состояние
    {
        Balance += e.Amount;                                                              // депозит +, снятие −
        Version++;                                                                        // версия растёт
    }

    public static Account Replay(IEnumerable<Event> events, Snapshot? from = null)        // свёртка событий
    {
        var a = from is null ? new Account() : new Account(from);                         // старт: пусто или снапшот
        foreach (var e in events) a.Apply(e);                                             // применяем по порядку
        return a;                                                                         // готовое состояние
    }
}

sealed class EventStore(string dir)                                                       // журнал: только дописывание
{
    readonly string _file = Path.Combine(dir, "events.jsonl");                            // события, по строке на событие
    readonly string _snapshots = Path.Combine(dir, "snapshots.json");                     // снапшоты по потокам

    public async Task<List<Event>> Read(string streamId)                                  // весь поток событий
        => (await ReadAll()).Where(x => x.Stream == streamId).Select(x => x.Event).ToList();   // фильтр по потоку

    async Task<List<(string Stream, Event Event)>> ReadAll()                              // разбор всего файла
    {
        if (!File.Exists(_file)) return [];                                               // журнала ещё нет
        var lines = await File.ReadAllLinesAsync(_file);                                  // читаем строки
        return lines.Where(l => l.Length > 0)                                             // пустые пропускаем
                    .Select(l => JsonSerializer.Deserialize<Row>(l)!)                      // JSON → запись
                    .Select(r => (r.Stream, new Event(r.Type, r.Amount))).ToList();        // пара поток-событие
    }

    public Task<bool> TryAppend(string streamId, long expectedVersion, Event e,
                                Func<List<Event>, bool>? guard = null)
        => AppendCore(streamId, expectedVersion, e, guard);                                // попытка без исключения

    public async Task Append(string streamId, long expectedVersion, Event e)
    {
        if (!await AppendCore(streamId, expectedVersion, e, null))                        // проверяем версию
            throw new InvalidOperationException("конкурентная запись");                    // не совпало — исключение
    }

    async Task<bool> AppendCore(string streamId, long expectedVersion, Event e,
                                Func<List<Event>, bool>? guard)
    {
        var current = await Read(streamId);                                               // что уже в потоке
        if (current.Count != expectedVersion) return false;                               // оптимистичная блокировка
        if (guard is not null && !guard(current)) return false;                           // инвариант агрегата
        await using var w = File.AppendText(_file);                                       // открываем на дозапись
        await w.WriteLineAsync(JsonSerializer.Serialize(new Row(streamId, e.Type, e.Amount)));   // одна строка JSONL
        return true;                                                                      // запись принята
    }

    public void SaveSnapshot(string streamId, Snapshot s)                                 // состояние на версии N
    {
        var map = File.Exists(_snapshots)                                                 // снапшоты уже есть?
            ? JsonSerializer.Deserialize<Dictionary<string, Snapshot>>(File.ReadAllText(_snapshots))!
            : new Dictionary<string, Snapshot>();                                         // иначе пустой словарь
        map[streamId] = s;                                                                // состояние этого потока
        File.WriteAllText(_snapshots, JsonSerializer.Serialize(map));                     // перезаписываем файл
    }

    public async Task<(Account Account, int Applied)> ReplayFromSnapshot(string streamId, Snapshot s)
    {
        var all = await Read(streamId);                                                   // все события потока
        var tail = all.Skip((int)s.Version).ToList();                                     // только хвост после снапшота
        return (Account.Replay(tail, s), tail.Count);                                     // состояние и сколько применили
    }

    record Row(string Stream, string Type, decimal Amount);                               // строка журнала
}

