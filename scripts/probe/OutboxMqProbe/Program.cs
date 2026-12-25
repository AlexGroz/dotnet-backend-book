using System.Text;                                     // Encoding.UTF8 — JSON-тело в байты
using System.Text.Json;                                // JsonSerializer — разбор payload из jsonb
using Npgsql;                                          // NpgsqlConnection, NpgsqlTransaction, NpgsqlDbType
using NpgsqlTypes;                                     // NpgsqlDbType.Jsonb — тип параметра jsonb
using RabbitMQ.Client;                                 // ConnectionFactory, IChannel, BasicProperties

const string Db = "Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=shop";  // pg из стенда
const string Amqp = "localhost";                       // rmq из стенда (guest/guest)
var mode = args.Length > 0 ? args[0] : "enqueue";      // какой шаг сквозного опыта запускаем

var factory = new ConnectionFactory { HostName = Amqp, UserName = "guest", Password = "guest" };  // фабрика AMQP

if (mode == "enqueue")                                 // шаг 1: бизнес-запись и outbox в одной транзакции
{
    await using var pg = new NpgsqlConnection(Db);      // соединение с PostgreSQL
    await pg.OpenAsync();                              // открыть
    await using (var ddl = new NpgsqlCommand(
        """
        DROP TABLE IF EXISTS outbox, shipments, processed_messages, orders;   -- чистим прошлые прогоны
        CREATE TABLE orders (id bigserial PRIMARY KEY, amount int NOT NULL, created_at timestamptz NOT NULL DEFAULT now());
        CREATE TABLE outbox (id bigserial PRIMARY KEY, message_id uuid NOT NULL UNIQUE,
                             payload jsonb NOT NULL, sent_at timestamptz NULL,
                             created_at timestamptz NOT NULL DEFAULT now());
        CREATE TABLE processed_messages (message_id uuid PRIMARY KEY, processed_at timestamptz NOT NULL DEFAULT now());
        CREATE TABLE shipments (order_id bigint PRIMARY KEY, amount int NOT NULL);
        """, pg))                                       // DDL — весь скрипт одной командой
    {
        await ddl.ExecuteNonQueryAsync();              // создать таблицы
    }
    await using var tx = await pg.BeginTransactionAsync();           // одна транзакция на заказ и событие
    long orderId;                                      // id созданного заказа
    await using (var insOrder = new NpgsqlCommand(
        "INSERT INTO orders (amount) VALUES (100) RETURNING id", pg, tx))  // бизнес-запись
    {
        orderId = (long)(await insOrder.ExecuteScalarAsync())!; // id заказа
    }
    var messageId = Guid.NewGuid();                    // ключ сообщения: по нему потребитель отличает повтор
    var payload = $"{{\"order_id\":{orderId},\"amount\":100}}";        // событие: что произошло
    await using (var insOutbox = new NpgsqlCommand(
        "INSERT INTO outbox (message_id, payload) VALUES (@id, @payload)", pg, tx))  // строка outbox
    {
        insOutbox.Parameters.AddWithValue("id", messageId);              // uuid — параметром
        insOutbox.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Jsonb) { Value = payload });  // jsonb
        await insOutbox.ExecuteNonQueryAsync();        // вставка в outbox
    }
    await tx.CommitAsync();                            // коммитим обе записи вместе
    Console.WriteLine($"enqueue: order_id={orderId}, message_id={messageId}, payload={payload}");
    return;
}

if (mode == "worker")                                  // шаг 2: воркер вычитывает outbox и публикует с confirm
{
    await using var pg = new NpgsqlConnection(Db);      // PostgreSQL
    await pg.OpenAsync();                              // открыть
    await using var mq = await factory.CreateConnectionAsync();       // RabbitMQ
    await using var ch = await mq.CreateChannelAsync(new CreateChannelOptions(  // канал с подтверждениями
        publisherConfirmationsEnabled: true,           // брокер подтверждает каждую публикацию
        publisherConfirmationTrackingEnabled: true));  // BasicPublishAsync ждёт confirm
    await ch.QueueDeclareAsync("orders.events", durable: true, exclusive: false, autoDelete: false);  // очередь

    await using var tx = await pg.BeginTransactionAsync();           // транзакция на пачку
    var rows = new List<(long Id, Guid MessageId, string Payload)>();  // что забрали
    await using (var select = new NpgsqlCommand(
        """
        SELECT id, message_id, payload::text          -- payload отдаём текстом
        FROM outbox
        WHERE sent_at IS NULL                          -- только неотправленные
        ORDER BY id
        LIMIT 10                                       -- пачкой по 10
        FOR UPDATE SKIP LOCKED                         -- чужие незакоммиченные строки пропускаем
        """, pg, tx))                                  // в той же транзакции
    {
        await using var reader = await select.ExecuteReaderAsync();  // читаем выборку
        while (await reader.ReadAsync())               // построчно
        {
            rows.Add((reader.GetInt64(0), reader.GetGuid(1), reader.GetString(2)));  // id, message_id, payload
        }
    }
    foreach (var row in rows)                          // публикуем каждую строку
    {
        var props = new BasicProperties                // свойства сообщения
        {
            Persistent = true,                         // сохранять на диск
            ContentType = "application/json",          // тело — JSON
            MessageId = row.MessageId.ToString(),      // ключ идемпотентности для потребителя
        };
        await ch.BasicPublishAsync(exchange: "", routingKey: "orders.events", mandatory: true,
            basicProperties: props, body: Encoding.UTF8.GetBytes(row.Payload));  // confirm дождались здесь
        await using var mark = new NpgsqlCommand(
            "UPDATE outbox SET sent_at = now() WHERE id = @id", pg, tx);         // отметить отправленной
        mark.Parameters.AddWithValue("id", row.Id);    // в той же транзакции
        await mark.ExecuteNonQueryAsync();             // UPDATE
        Console.WriteLine($"worker: опубликовано message_id={row.MessageId}, sent_at проставлен");
    }
    await tx.CommitAsync();                            // confirm уже был — фиксируем отметки
    Console.WriteLine($"worker: пачка={rows.Count}");   // сколько за один проход
    return;
}

if (mode == "consume")                                 // шаг 3: потребитель с processed_messages
{
    await using var pg = new NpgsqlConnection(Db);      // PostgreSQL
    await pg.OpenAsync();                              // открыть
    await using var mq = await factory.CreateConnectionAsync();       // RabbitMQ
    await using var ch = await mq.CreateChannelAsync(); // канал без confirm: только чтение
    await ch.QueueDeclareAsync("orders.events", durable: true, exclusive: false, autoDelete: false);  // очередь
    await Task.Delay(200);                             // дать публикациям дойти до очереди
    int got = 0, applied = 0, duplicates = 0;          // счётчики прохода
    while (true)                                       // читаем, пока очередь не опустеет
    {
        var d = await ch.BasicGetAsync("orders.events", autoAck: false);  // ручной ack
        if (d is null) break;                          // пусто — конец
        got++;                                         // сколько получили
        var messageId = Guid.Parse(d.BasicProperties.MessageId!);        // MessageId от продюсера
        await using var tx = await pg.BeginTransactionAsync();           // отметка и эффект вместе
        int inserted;                                  // 1 — новое, 0 — повтор
        await using (var mark = new NpgsqlCommand(
            "INSERT INTO processed_messages (message_id) VALUES (@id) ON CONFLICT DO NOTHING", pg, tx))
        {
            mark.Parameters.AddWithValue("id", messageId);               // ключ сообщения
            inserted = await mark.ExecuteNonQueryAsync();                // число вставленных отметок
        }
        if (inserted == 1)                             // новое сообщение — делаем эффект
        {
            var doc = JsonDocument.Parse(Encoding.UTF8.GetString(d.Body.Span)).RootElement;  // {"order_id":…}
            await using var ship = new NpgsqlCommand(
                "INSERT INTO shipments (order_id, amount) VALUES (@o, @a)", pg, tx);  // эффект: отгрузка
            ship.Parameters.AddWithValue("o", doc.GetProperty("order_id").GetInt64()); // id заказа
            ship.Parameters.AddWithValue("a", doc.GetProperty("amount").GetInt32());   // сумма
            await ship.ExecuteNonQueryAsync();         // вставили отгрузку
            applied++;                                 // счётчик применённых
        }
        else duplicates++;                             // повтор: эффект не применяем
        await tx.CommitAsync();                        // фиксируем отметку и эффект
        await ch.BasicAckAsync(d.DeliveryTag, multiple: false);  // ack только после коммита
        Console.WriteLine($"consume: message_id={messageId} inserted={inserted} → {(inserted == 1 ? "applied" : "duplicate")}");
    }
    Console.WriteLine($"consume: получено={got}, applied={applied}, duplicate={duplicates}");
    return;
}

if (mode == "redeliver")                               // шаг 4: смоделировать повторную доставку
{
    await using var pg = new NpgsqlConnection(Db);      // PostgreSQL
    await pg.OpenAsync();                              // открыть
    Guid messageId; string payload;                    // что будем отправлять повторно
    await using (var q = new NpgsqlCommand("SELECT message_id, payload::text FROM outbox ORDER BY id LIMIT 1", pg))
    await using (var r = await q.ExecuteReaderAsync()) // читаем первую строку outbox
    {
        await r.ReadAsync();                           // одна строка есть
        messageId = r.GetGuid(0);                      // её MessageId
        payload = r.GetString(1);                      // её тело
    }
    await using var mq = await factory.CreateConnectionAsync();       // RabbitMQ
    await using var ch = await mq.CreateChannelAsync(new CreateChannelOptions(true, true));  // с confirm
    await ch.QueueDeclareAsync("orders.events", durable: true, exclusive: false, autoDelete: false);  // очередь
    var props = new BasicProperties { Persistent = true, ContentType = "application/json", MessageId = messageId.ToString() };
    await ch.BasicPublishAsync(exchange: "", routingKey: "orders.events", mandatory: true,
        basicProperties: props, body: Encoding.UTF8.GetBytes(payload));  // тот же MessageId — дубль в очереди
    Console.WriteLine($"redeliver: повторно отправлено message_id={messageId} с тем же MessageId");
    return;
}

if (mode == "summary")                                 // шаг 5: итоговые счётчики
{
    await using var pg = new NpgsqlConnection(Db);      // PostgreSQL
    await pg.OpenAsync();                              // открыть
    await using var q = new NpgsqlCommand(
        "SELECT (SELECT count(*) FROM orders)::int, (SELECT count(*) FROM shipments)::int, " +
        "(SELECT count(*) FROM processed_messages)::int, (SELECT count(*) FROM outbox WHERE sent_at IS NULL)::int", pg);
    await using var r = await q.ExecuteReaderAsync();  // один ряд с четырьмя числами
    await r.ReadAsync();                               // получили
    Console.WriteLine($"итог: orders={r.GetInt32(0)}, shipments={r.GetInt32(1)}, " +
                      $"processed_messages={r.GetInt32(2)}, outbox_unsent={r.GetInt32(3)}");
    return;
}
