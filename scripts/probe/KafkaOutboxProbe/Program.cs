using System.Text;                                     // Encoding.UTF8 — JSON-тело в байты
using Confluent.Kafka;                                 // ProducerConfig, ConsumerConfig, Message
using Npgsql;                                          // NpgsqlConnection, NpgsqlCommand
using NpgsqlTypes;                                     // NpgsqlDbType.Jsonb — тип параметра jsonb

const string Db = "Host=localhost;Port=5433;Username=postgres;Password=postgres;Database=shop";  // pg-outbox
const string Brokers = "localhost:29093";              // брокер стенда kafka-outbox
const string Topic = "orders.events";                  // топик событий
var mode = args.Length > 0 ? args[0] : "enqueue";      // какой шаг запускаем

if (mode == "enqueue")                                 // шаг 1: заказы и события — одной транзакцией БД
{
    await using var pg = new NpgsqlConnection(Db);      // соединение с PostgreSQL
    await pg.OpenAsync();                              // открыть
    await using (var ddl = new NpgsqlCommand(
        """
        DROP TABLE IF EXISTS outbox, orders;          -- чистим прошлые прогоны
        CREATE TABLE orders (id bigserial PRIMARY KEY, amount int NOT NULL, created_at timestamptz NOT NULL DEFAULT now());
        CREATE TABLE outbox (
            id bigserial PRIMARY KEY,                 -- порядок событий
            aggregate_id text NOT NULL,               -- ключ партиционирования: id заказа
            payload jsonb NOT NULL,                   -- событие целиком
            sent_at timestamptz NULL,                 -- NULL — ещё не отправлено
            created_at timestamptz NOT NULL DEFAULT now());
        """, pg))                                      // DDL одной командой
    {
        await ddl.ExecuteNonQueryAsync();              // создать таблицы
    }
    await using var tx = await pg.BeginTransactionAsync();           // одна транзакция на всё
    long id1, id2;                                     // id созданных заказов
    await using (var ins = new NpgsqlCommand("INSERT INTO orders (amount) VALUES (100), (70) RETURNING id", pg, tx))
    await using (var r = await ins.ExecuteReaderAsync())  // читаем id двух строк
    {
        await r.ReadAsync(); id1 = r.GetInt64(0);      // id первого заказа
        await r.ReadAsync(); id2 = r.GetInt64(0);      // id второго заказа
    }
    var events = new (string Aggregate, string Payload)[]                 // два события для order-1, одно для order-2
    {
        ($"order-{id1}", $"{{\"event\":\"OrderCreated\",\"order_id\":{id1},\"amount\":100}}"),  // order-1 создан
        ($"order-{id1}", $"{{\"event\":\"OrderPaid\",\"order_id\":{id1},\"amount\":100}}"),     // order-1 оплачен
        ($"order-{id2}", $"{{\"event\":\"OrderCreated\",\"order_id\":{id2},\"amount\":70}}"),   // order-2 создан
    };
    foreach (var e in events)                          // три строки outbox в той же транзакции
    {
        await using var insOutbox = new NpgsqlCommand(
            "INSERT INTO outbox (aggregate_id, payload) VALUES (@a, @p)", pg, tx);  // строка outbox
        insOutbox.Parameters.AddWithValue("a", e.Aggregate);                    // ключ партиции
        insOutbox.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Jsonb) { Value = e.Payload });  // jsonb
        await insOutbox.ExecuteNonQueryAsync();        // вставка
    }
    await tx.CommitAsync();                            // коммитим заказы и outbox вместе
    Console.WriteLine($"enqueue: orders=2 (id={id1},{id2}), outbox=3");         // итог шага
    Console.WriteLine($"enqueue: keys={events[0].Aggregate}, {events[1].Aggregate}, {events[2].Aggregate}");  // ключи событий
    return;
}

if (mode == "worker")                                  // шаг 2: воркер читает outbox и публикует в Kafka
{
    await using var pg = new NpgsqlConnection(Db);      // PostgreSQL
    await pg.OpenAsync();                              // открыть
    var producerConfig = new ProducerConfig            // продюсер Kafka
    {
        BootstrapServers = Brokers,                    // адрес брокера
        ClientId = "outbox-worker",                    // имя клиента
        Acks = Acks.All,                               // подтверждения от всех реплик
        EnableIdempotence = true,                      // без дублей при ретраях продюсера
    };
    using var producer = new ProducerBuilder<string, string>(producerConfig).Build();  // ключ и значение — строки
    await using var tx = await pg.BeginTransactionAsync();           // пачка строк — одна транзакция
    var rows = new List<(long Id, string Aggregate, string Payload)>();  // что забрали
    await using (var select = new NpgsqlCommand(
        """
        SELECT id, aggregate_id, payload::text         -- payload отдаём текстом
        FROM outbox
        WHERE sent_at IS NULL                          -- только неотправленные
        ORDER BY id                                    -- порядок событий сохраняется
        LIMIT 10                                       -- пачкой по 10
        FOR UPDATE SKIP LOCKED                         -- чужие незакоммиченные строки пропускаем
        """, pg, tx))
    {
        await using var r = await select.ExecuteReaderAsync();    // выборка
        while (await r.ReadAsync())                    // построчно
        {
            rows.Add((r.GetInt64(0), r.GetString(1), r.GetString(2)));  // id, aggregate_id, payload
        }
    }
    foreach (var row in rows)                          // публикуем каждое событие
    {
        var dr = await producer.ProduceAsync(Topic, new Message<string, string>
        {
            Key = row.Aggregate,                       // AggregateId — ключ: порядок в партиции сохраняется
            Value = row.Payload,                       // тело события
        });
        Console.WriteLine($"worker: key={row.Aggregate} partition={dr.Partition.Value} offset={dr.Offset.Value}");
        await using var mark = new NpgsqlCommand(
            "UPDATE outbox SET sent_at = now() WHERE id = @id", pg, tx);  // отметить отправленной
        mark.Parameters.AddWithValue("id", row.Id);    // id строки
        await mark.ExecuteNonQueryAsync();             // UPDATE в той же транзакции
    }
    await tx.CommitAsync();                            // фиксируем отметки
    Console.WriteLine($"worker: пачка={rows.Count}");   // сколько отправили за проход
    return;
}

if (mode == "consume")                                 // шаг 3: потребитель читает события из Kafka
{
    var consumerConfig = new ConsumerConfig            // потребитель
    {
        BootstrapServers = Brokers,                    // адрес брокера
        GroupId = "outbox-demo",                       // группа потребителя
        AutoOffsetReset = AutoOffsetReset.Earliest,    // читать с начала журнала
        EnableAutoCommit = false,                      // оффсет коммитим сами
    };
    using var consumer = new ConsumerBuilder<string, string>(consumerConfig).Build();  // строки
    consumer.Subscribe(Topic);                         // подписка на топик
    int got = 0;                                       // сколько прочитали
    var deadline = DateTime.UtcNow.AddSeconds(10);     // максимум 10 с на первое сообщение
    while (DateTime.UtcNow < deadline)
    {
        var cr = consumer.Consume(TimeSpan.FromMilliseconds(500));   // ждём до 500 мс
        if (cr is null) { if (got > 0) break; continue; }            // тишина после данных — конец
        Console.WriteLine($"consume: key={cr.Message.Key} partition={cr.Partition.Value} offset={cr.Offset.Value} value={cr.Message.Value}");
        consumer.Commit(cr);                           // оффсет — после обработки
        got++;                                         // счётчик
        deadline = DateTime.UtcNow.AddSeconds(2);      // ждём тишины 2 с
    }
    Console.WriteLine($"consume: всего {got}");
    return;
}
