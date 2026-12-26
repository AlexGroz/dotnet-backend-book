using System.Diagnostics;                              // Stopwatch — замер времени опытов
using System.Net;                                      // DnsEndPoint — адрес узла Redlock
using Microsoft.Extensions.Caching.Memory;             // MemoryCache — локальный кэш L1
using RedLockNet;                                      // RedLockFactory, RedLockEndPoint
using RedLockNet.SERedis;                              // RedLockFactory.Create — фабрика поверх StackExchange.Redis
using RedLockNet.SERedis.Configuration;                // RedLockEndPoint, список узлов
using StackExchange.Redis;                             // ConnectionMultiplexer, IDatabase, Transaction, ISubscriber

const string Redis = "localhost:6379";                 // основной Redis стенда (контейнер rds)
var mode = args.Length > 0 ? args[0] : "pipelines";    // какой опыт запускаем

if (mode == "pipelines")                               // опыт: последовательно против пачки
{
    await using var mux = await ConnectionMultiplexer.ConnectAsync(Redis);  // одно соединение на процесс
    var db = mux.GetDatabase(1);                       // отдельная БД 1, чтобы не мешать главам
    await db.ExecuteAsync("FLUSHDB");                  // старт с чистого листа

    const int N = 500;                                 // сколько ключей пишем в каждом опыте
    for (int run = 1; run <= 3; run++)                 // три прогона: видно разброс, а не одну цифру
    {
        var sw = Stopwatch.StartNew();                 // замер последовательного варианта
        for (int i = 0; i < N; i++)
        {
            await db.StringSetAsync($"seq:{run}:{i}", i.ToString());  // ждём ответ на каждую команду
        }
        sw.Stop();                                     // конец замера
        long seqMs = sw.ElapsedMilliseconds;           // время последовательного прогона

        var batch = db.CreateBatch();                  // пачка: команды копятся и уходят одним пакетом
        var tasks = new List<Task<bool>>(N);           // сюда соберём ответы на команды пачки
        sw.Restart();                                  // старт замера пачки
        for (int i = 0; i < N; i++)
        {
            tasks.Add(batch.StringSetAsync($"bat:{run}:{i}", i.ToString()));  // в пачке ещё ничего не отправлено
        }
        batch.Execute();                               // отправляем накопленное разом
        await Task.WhenAll(tasks);                     // дожидаемся ответов на все команды
        sw.Stop();                                     // конец замера
        Console.WriteLine($"run {run}: последовательно {N} = {seqMs} мс; пачкой {N} = {sw.ElapsedMilliseconds} мс; " +
                          $"первый ответ пачки = {tasks[0].Result}");   // ответы пачки получены
    }
    Console.WriteLine($"ключей seq={await db.KeyExistsAsync("seq:1:0")}, bat={await db.KeyExistsAsync("bat:1:0")}");
    return;
}

if (mode == "tx")                                      // опыт: транзакции и WATCH
{
    await using var mux = await ConnectionMultiplexer.ConnectAsync(Redis);  // соединение
    var db = mux.GetDatabase(1);                       // та же БД 1
    await db.ExecuteAsync("FLUSHDB");                  // чистый лист
    await db.StringSetAsync("tx:balance", "100");      // стартовый баланс

    var tran1 = db.CreateTransaction();                // MULTI … EXEC, собранный клиентом
    tran1.AddCondition(Condition.StringEqual("tx:balance", "100"));  // WATCH + проверка значения перед EXEC
    var set1 = tran1.StringSetAsync("tx:balance", "90");             // команда уйдёт, только если условие совпало
    bool ok1 = await tran1.ExecuteAsync();             // true — условие совпало, транзакция применена
    Console.WriteLine($"попытка 1 (условие 100): executed={ok1}, balance={await db.StringGetAsync("tx:balance")}, set1={await set1}");

    var tran2 = db.CreateTransaction();                // вторая попытка с тем же условием
    tran2.AddCondition(Condition.StringEqual("tx:balance", "100"));  // а значение уже 90 — условие не совпадёт
    var set2 = tran2.StringSetAsync("tx:balance", "80");             // эта команда не выполнится
    bool ok2 = await tran2.ExecuteAsync();             // false — EXEC не выполнялся
    string set2Result;                                 // что стало с задачей невыполненной команды
    try { set2Result = (await set2).ToString(); } catch (Exception ex) { set2Result = ex.GetType().Name; }  // EXEC не было — задача отменена
    Console.WriteLine($"попытка 2 (условие 100): executed={ok2}, balance={await db.StringGetAsync("tx:balance")}, set2={set2Result}");

    var tran3 = db.CreateTransaction();                // третья попытка — уже на правильное значение
    tran3.AddCondition(Condition.StringEqual("tx:balance", "90"));   // условие на то, что лежит сейчас
    var set3 = tran3.StringSetAsync("tx:balance", "80");             // теперь команда применится
    bool ok3 = await tran3.ExecuteAsync();             // true
    Console.WriteLine($"попытка 3 (условие 90): executed={ok3}, balance={await db.StringGetAsync("tx:balance")}, set3={await set3}");

    var tran4 = db.CreateTransaction();                // опыт: ошибка одной команды внутри MULTI
    var ops = new List<Task>();                        // задачи команд транзакции
    ops.Add(tran4.StringSetAsync("tx:a", "abc"));      // применится
    ops.Add(tran4.StringIncrementAsync("tx:a"));       // ошибка выполнения: "abc" не число
    ops.Add(tran4.StringSetAsync("tx:b", "2"));        // применится, хотя предыдущая упала
    bool ok4 = await tran4.ExecuteAsync();             // EXEC выполнит все команды
    Console.WriteLine($"ошибка внутри MULTI: executed={ok4}");
    foreach (var op in ops)                            // смотрим результат каждой команды
    {
        try { await op; Console.WriteLine("  команда: выполнена"); }   // успешная команда
        catch (Exception ex) { Console.WriteLine($"  ошибка: {ex.Message}"); }  // упавшая — текст ошибки Redis
    }
    Console.WriteLine($"после ошибки: tx:a={await db.StringGetAsync("tx:a")}, tx:b={await db.StringGetAsync("tx:b")}");
    return;
}

if (mode == "pubsub")                                  // опыт: L1 MemoryCache + L2 Redis + инвалидация через Pub/Sub
{
    await using var muxA = await ConnectionMultiplexer.ConnectAsync(Redis);  // «реплика A»: своё соединение
    await using var muxB = await ConnectionMultiplexer.ConnectAsync(Redis);  // «реплика B»: своё соединение
    var db = muxA.GetDatabase(2);                      // L2 — Redis, БД 2
    await db.ExecuteAsync("FLUSHDB");                  // чистим L2
    using var l1A = new MemoryCache(new MemoryCacheOptions());  // локальный кэш реплики A
    using var l1B = new MemoryCache(new MemoryCacheOptions());  // локальный кэш реплики B
    const string Channel = "cache:invalidation";       // канал, по которому реплики сбрасывают L1

    await muxA.GetSubscriber().SubscribeAsync(RedisChannel.Literal(Channel), (_, msg) =>  // A слушает канал инвалидации
    {
        l1A.Remove(msg.ToString());                    // сбрасываем свой L1 по имени ключа
        Console.WriteLine($"A: событие {msg} → L1 очищен");
    });
    await muxB.GetSubscriber().SubscribeAsync(RedisChannel.Literal(Channel), (_, msg) =>  // B слушает тот же канал
    {
        l1B.Remove(msg.ToString());                    // сбрасываем свой L1
        Console.WriteLine($"B: событие {msg} → L1 очищен");
    });

    async Task<string> GetAsync(IMemoryCache l1, string key)              // чтение: сначала L1, потом L2
    {
        if (l1.TryGetValue(key, out string? cached))                      // L1 — память процесса
        {
            Console.WriteLine($"  L1 hit {key}={cached}");                // ответ из памяти, без сети
            return cached!;                                               // Redis не трогали
        }
        var value = (await db.StringGetAsync(key)).ToString();            // L1 пуст — идём в Redis
        l1.Set(key, value, TimeSpan.FromMinutes(1));                      // кладём в L1 на минуту
        Console.WriteLine($"  L1 miss {key} → Redis → {value}");          // видно, что был поход в L2
        return value;                                                     // возвращаем значение
    }

    await db.StringSetAsync("product:42", "price=100");                   // L2: начальное значение
    Console.WriteLine("A читает:");                                        // реплика A прогревает свой L1
    await GetAsync(l1A, "product:42");                                     // A: L1 miss → Redis → price=100
    Console.WriteLine("B читает:");                                        // реплика B прогревает свой L1
    await GetAsync(l1B, "product:42");                                     // B: L1 miss → Redis → price=100

    await db.StringSetAsync("product:42", "price=200");                   // данные обновили: пишем в L2
    long receivers = await muxA.GetSubscriber().PublishAsync(RedisChannel.Literal(Channel), "product:42");  // событие всем репликам
    Console.WriteLine($"Publish: получателей={receivers}");               // сколько подписчиков получило
    await Task.Delay(200);                                                // дать обработчикам отработать

    Console.WriteLine("A читает после инвалидации:");                      // у A L1 уже очищен
    await GetAsync(l1A, "product:42");                                     // A: L1 miss → Redis → price=200
    Console.WriteLine("B читает после инвалидации:");                      // у B тоже
    await GetAsync(l1B, "product:42");                                     // B: L1 miss → Redis → price=200
    Console.WriteLine("B читает ещё раз (L1 снова заполнен):");            // повторное чтение — снова L1 hit
    await GetAsync(l1B, "product:42");                                     // B: L1 hit → price=200
    return;
}

if (mode == "redlock")                                 // опыт: RedLock.net на трёх независимых узлах
{
    var endPoints = new List<RedLockEndPoint>          // три независимых Redis, а не реплики одного
    {
        new DnsEndPoint("localhost", 7010),            // узел rl1
        new DnsEndPoint("localhost", 7011),            // узел rl2
        new DnsEndPoint("localhost", 7012),            // узел rl3
    };
    using var factory = RedLockFactory.Create(endPoints);  // фабрика держит соединения; одна на приложение
    var expiry = TimeSpan.FromSeconds(2);              // TTL лока на каждом узле

    await using var held = await factory.CreateLockAsync("job:nightly", expiry);  // взять лок
    Console.WriteLine($"первая реплика взяла: {held.IsAcquired}");                // True — большинство узлов за

    await using var second = await factory.CreateLockAsync("job:nightly", expiry, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(100));  // вторая реплика ждёт до 300 мс
    Console.WriteLine($"вторая реплика взяла: {second.IsAcquired}");              // False — лок занят

    await using var rl1 = await ConnectionMultiplexer.ConnectAsync("localhost:7010");  // смотрим ключ на узле 1
    var rl1Db = rl1.GetDatabase();                     // БД узла rl1
    await Task.Delay(50);                              // дать ключу лечь на узел
    var keys = (string[])(await rl1Db.ExecuteAsync("KEYS", "redlock:*"))!;  // имя ключа, которое ставит библиотека
    Console.WriteLine($"ключи на rl1: {string.Join(", ", keys)}");  // redlock:job:nightly
    Console.WriteLine($"ttl на rl1 сразу: {rl1Db.KeyTimeToLive("redlock:job:nightly")}");  // ~2 с

    await Task.Delay(3500);                            // держим лок дольше TTL (2 с) — таймер продлевает
    Console.WriteLine($"через 3,5 с: ttl={rl1Db.KeyTimeToLive("redlock:job:nightly")}, держу={held.IsAcquired}");  // ключ жив, лок всё ещё наш

    await using var third = await factory.CreateLockAsync("job:nightly", expiry, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(100));  // ещё одна попытка соседа
    Console.WriteLine($"третья реплика через 3,5 с взяла: {third.IsAcquired}");    // False — продление работает

    await held.DisposeAsync();                         // отпускаем лок до выхода из using
    await Task.Delay(100);                             // дать команде удаления дойти до узла
    Console.WriteLine($"после Dispose: ключ есть={await rl1Db.KeyExistsAsync("redlock:job:nightly")}");  // ключа нет
    return;
}

if (mode == "lists")                                   // опыт: LPUSH/RPUSH одним значением и массивом (глава 4)
{
    await using var mux = await ConnectionMultiplexer.ConnectAsync(Redis);  // одно соединение
    var db = mux.GetDatabase(4);                       // БД 4: отдельная от других опытов
    await db.KeyDeleteAsync("q");                      // DEL q — чистим ключ от прошлых запусков
    await db.ListRightPushAsync("q", new RedisValue[] { "task-1", "task-2" });  // RPUSH q task-1 task-2
    Console.WriteLine($"lpop:   {await db.ListLeftPopAsync("q")}");      // LPOP q — первый с левого конца
    Console.WriteLine($"length: {await db.ListLengthAsync("q")}");       // LLEN q — сколько осталось
    var lenAfter = await db.ListRightPushAsync("q", "task-3");          // RPUSH q task-3 одним значением
    Console.WriteLine($"pushed task-3, length: {lenAfter}");            // новая длина списка
    await db.ListRightPushAsync("q", new RedisValue[] { "task-4", "task-5" });  // RPUSH пачкой
    Console.WriteLine($"q: {string.Join(", ", await db.ListRangeAsync("q"))}");  // LRANGE q 0 -1
    await db.ListLeftPushAsync("q", "task-0");                          // LPUSH q task-0 — в левый конец
    Console.WriteLine($"after lpush task-0: {string.Join(", ", await db.ListRangeAsync("q"))}");
    var lenAfterLeft = await db.ListLeftPushAsync("q", new RedisValue[] { "task-6", "task-7" });  // LPUSH пачкой
    Console.WriteLine($"after lpush task-6 task-7 (len {lenAfterLeft}): {string.Join(", ", await db.ListRangeAsync("q"))}");
    return;
}

if (mode == "sets")                                    // опыт: SADD одним элементом (bool) и массивом (long), глава 4
{
    await using var mux = await ConnectionMultiplexer.ConnectAsync(Redis);  // одно соединение
    var db = mux.GetDatabase(4);                       // БД 4: отдельная от других опытов
    await db.KeyDeleteAsync("tags:post:1");            // DEL — начинаем с чистого ключа
    bool addedNew = await db.SetAddAsync("tags:post:1", "redis");       // SADD одним элементом → bool
    Console.WriteLine($"added redis: {addedNew}");     // True — элемента ещё не было
    long addedByArray = await db.SetAddAsync("tags:post:1", new RedisValue[] { "redis", "cache", "dotnet" });
    Console.WriteLine($"array added: {addedByArray}"); // 2: redis уже есть, добавились cache и dotnet
    bool addedAgain = await db.SetAddAsync("tags:post:1", "redis");     // повтор того же элемента → False
    Console.WriteLine($"added redis again: {addedAgain}");              // False — множество не изменилось
    Console.WriteLine($"contains redis: {await db.SetContainsAsync("tags:post:1", "redis")}");  // True
    Console.WriteLine($"contains cobol: {await db.SetContainsAsync("tags:post:1", "cobol")}");  // False
    Console.WriteLine($"length:         {await db.SetLengthAsync("tags:post:1")}");              // 3
    return;
}
