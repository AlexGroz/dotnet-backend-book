using System.Text;                                     // Encoding.UTF8 — тело сообщения в строку
using Confluent.Kafka;                                 // ProducerConfig, ConsumerConfig, Message, Acks
using Confluent.SchemaRegistry;                        // CachedSchemaRegistryClient, SchemaRegistryConfig
using Confluent.Kafka.SyncOverAsync;                    // AsSyncOverAsync — адаптер async-десериализатора
using Confluent.SchemaRegistry.Serdes;                 // JsonSerializer<T>, JsonDeserializer<T>
using Newtonsoft.Json;                                 // JsonProperty — имя и обязательность поля в JSON Schema

const string Brokers = "localhost:29092";              // брокер стенда kafka-sr
const string RegistryUrl = "http://localhost:8081";    // HTTP API Schema Registry стенда
const string Topic = "orders";                         // топик: subject по умолчанию — orders-value
var mode = args.Length > 0 ? args[0] : "produce";      // какой шаг опыта запускаем

using var registry = new CachedSchemaRegistryClient(new SchemaRegistryConfig { Url = RegistryUrl }); // клиент реестра
var producerConfig = new ProducerConfig { BootstrapServers = Brokers, Acks = Acks.All, EnableIdempotence = true }; // надёжная запись

ConsumerConfig ConsumerConfig(string group) => new()   // настройки потребителя для каждой группы
{
    BootstrapServers = Brokers,                        // адрес брокера
    GroupId = group,                                   // своя группа на каждый опыт
    AutoOffsetReset = AutoOffsetReset.Earliest,        // читать с начала, если коммита нет
    EnableAutoCommit = false,                          // оффсет коммитим сами
};

if (mode == "produce")                                 // опыт 1: продюсер сам регистрирует схему
{
    using var producer = new ProducerBuilder<string, OrderCreatedV1>(producerConfig)
        .SetValueSerializer(new JsonSerializer<OrderCreatedV1>(registry))  // схема из типа + авторегистрация
        .Build();
    var dr = await producer.ProduceAsync(Topic, new Message<string, OrderCreatedV1>
    {
        Key = "order-1",                               // ключ — id заказа: одна партиция на заказ
        Value = new OrderCreatedV1 { Id = "order-1", Amount = 100 },  // событие
    });
    Console.WriteLine($"produce: partition={dr.Partition.Value} offset={dr.Offset.Value} value={dr.Message.Value}");
    var subjects = await registry.GetAllSubjectsAsync();                  // что появилось в реестре
    Console.WriteLine($"subjects: {string.Join(", ", subjects)}");        // orders-value
    var v1 = await registry.GetRegisteredSchemaAsync("orders-value", 1);  // схема версии 1
    Console.WriteLine($"схема: id={v1.Id} version={v1.Version} type={v1.Schema.SchemaType}");
    Console.WriteLine($"схема JSON: {v1.Schema.SchemaString}");
    return;
}

if (mode == "consume")                                 // опыт 2: потребитель читает по id схемы из заголовка
{
    using var consumer = new ConsumerBuilder<string, OrderCreatedV1>(ConsumerConfig("sr-demo"))
        .SetValueDeserializer(new JsonDeserializer<OrderCreatedV1>(registry).AsSyncOverAsync())  // тот же контракт V1
        .Build();
    consumer.Subscribe(Topic);
    int got = 0;                                       // сколько прочитали
    var deadline = DateTime.UtcNow.AddSeconds(10);     // максимум 10 с на первое сообщение
    while (DateTime.UtcNow < deadline)
    {
        var cr = consumer.Consume(TimeSpan.FromMilliseconds(500));   // ждём сообщение до 500 мс
        if (cr is null) { if (got > 0) break; continue; }            // тишина после данных — конец
        Console.WriteLine($"consume: key={cr.Message.Key} id={cr.Message.Value.Id} amount={cr.Message.Value.Amount} " +
                          $"partition={cr.Partition.Value} offset={cr.Offset.Value}");
        consumer.Commit(cr);                           // оффсет — после обработки
        got++;                                         // счётчик
        deadline = DateTime.UtcNow.AddSeconds(2);      // после сообщения ждём тишины 2 с
    }
    Console.WriteLine($"consume: всего {got}");
    return;
}

if (mode == "raw")                                     // опыт 3: байты сообщения как они лежат в Kafka
{
    using var raw = new ConsumerBuilder<byte[], byte[]>(ConsumerConfig("sr-raw")).Build();  // без десериализатора
    raw.Subscribe(Topic);
    ConsumeResult<byte[], byte[]>? got = null;         // первое сообщение
    var deadline = DateTime.UtcNow.AddSeconds(10);     // максимум 10 с
    while (got is null && DateTime.UtcNow < deadline)  // ждём сообщение
    {
        got = raw.Consume(TimeSpan.FromMilliseconds(500));   // null — за 500 мс тишина
    }
    if (got is null) { Console.WriteLine("raw: сообщений нет"); return; }  // пусто
    var b = got.Message.Value!;                        // байты значения как есть
    Console.WriteLine($"raw: длина={b.Length}");       // полная длина значения
    Console.WriteLine($"raw: первые 5 байт = {string.Join(" ", b.Take(5).Select(x => x.ToString("X2")))}");  // 00 00 00 00 01
    int schemaId = (b[1] << 24) | (b[2] << 16) | (b[3] << 8) | b[4];  // id схемы: 4 байта big-endian
    Console.WriteLine($"raw: magic=0x{b[0]:X2} schemaId={schemaId}");     // 0x00 и id из реестра
    Console.WriteLine($"raw: payload={Encoding.UTF8.GetString(b, 5, b.Length - 5)}");  // JSON после заголовка
    raw.Commit(got);                                   // сдвинуть оффсет группы sr-raw
    return;
}

if (mode == "evolve")                                  // опыт 4: совместимая эволюция — новое необязательное поле
{
    using var producer = new ProducerBuilder<string, OrderCreatedV2>(producerConfig)
        .SetValueSerializer(new JsonSerializer<OrderCreatedV2>(registry))  // схема V2 с полем note
        .Build();
    var dr = await producer.ProduceAsync(Topic, new Message<string, OrderCreatedV2>
    {
        Key = "order-2",                               // новый заказ
        Value = new OrderCreatedV2 { Id = "order-2", Amount = 200, Note = "rush" },  // с новым полем
    });
    Console.WriteLine($"evolve: partition={dr.Partition.Value} offset={dr.Offset.Value} value={dr.Message.Value}");
    var versions = await registry.GetSubjectVersionsAsync("orders-value");   // версии subject'а
    Console.WriteLine($"versions: {string.Join(", ", versions)}");           // 1, 2
    var v2 = await registry.GetRegisteredSchemaAsync("orders-value", 2);    // схема версии 2
    Console.WriteLine($"схема V2: id={v2.Id} version={v2.Version}: {v2.Schema.SchemaString}");

    using var consumer = new ConsumerBuilder<string, OrderCreatedV2>(ConsumerConfig("sr-demo-v2"))
        .SetValueDeserializer(new JsonDeserializer<OrderCreatedV2>(registry, new JsonDeserializerConfig { UseLatestVersion = true }).AsSyncOverAsync())  // читающая схема — последняя из реестра
        .Build();
    consumer.Subscribe(Topic);
    int got = 0;                                       // сколько прочитали
    var deadline = DateTime.UtcNow.AddSeconds(10);     // максимум 10 с на первое сообщение
    while (DateTime.UtcNow < deadline)
    {
        var cr = consumer.Consume(TimeSpan.FromMilliseconds(500));   // ждём до 500 мс
        if (cr is null) { if (got > 0) break; continue; }            // тишина после данных — конец
        Console.WriteLine($"v2-consume: key={cr.Message.Key} id={cr.Message.Value.Id} amount={cr.Message.Value.Amount} " +
                          $"note={cr.Message.Value.Note ?? "<null>"}");   // у старого сообщения note пуст
        consumer.Commit(cr);                           // коммит после обработки
        got++;                                         // счётчик
        deadline = DateTime.UtcNow.AddSeconds(2);      // ждём тишины 2 с
    }
    Console.WriteLine($"v2-consume: всего {got}");
    return;
}

if (mode == "break")                                   // опыт 5: ломающая эволюция — реестр говорит 409
{
    using var producer = new ProducerBuilder<string, OrderCreatedV3>(producerConfig)
        .SetValueSerializer(new JsonSerializer<OrderCreatedV3>(registry))  // схема V3 без обязательного amount
        .Build();
    try
    {
        await producer.ProduceAsync(Topic, new Message<string, OrderCreatedV3>
        {
            Key = "order-3",                           // третий заказ
            Value = new OrderCreatedV3 { Id = "order-3", Note = "x" },  // amount отсутствует
        });
        Console.WriteLine("break: неожиданно зарегистрировано");  // сюда попасть не должны
    }
    catch (Exception ex)                               // реестр отказал
    {
        for (var e = ex; e is not null; e = e.InnerException)       // печатаем всю цепочку
            Console.WriteLine($"break: {e.GetType().Name}: {e.Message}");
    }
    var versions = await registry.GetSubjectVersionsAsync("orders-value");   // версий по-прежнему две
    Console.WriteLine($"versions после отказа: {string.Join(", ", versions)}");
    return;
}

public record OrderCreatedV1                           // контракт версии 1
{
    [JsonProperty("id", Required = Required.Always)]   // обязательное поле id
    public string Id { get; init; } = "";              // идентификатор заказа
    [JsonProperty("amount", Required = Required.Always)]   // обязательное поле amount
    public int Amount { get; init; }                   // сумма
}

public record OrderCreatedV2                           // контракт версии 2: добавлено необязательное поле
{
    [JsonProperty("id", Required = Required.Always)]   // обязательное поле id
    public string Id { get; init; } = "";              // идентификатор заказа
    [JsonProperty("amount", Required = Required.Always)]   // обязательное поле amount
    public int Amount { get; init; }                   // сумма
    [JsonProperty("note")]                             // необязательное поле: в required не попадает
    public string? Note { get; init; }                 // заметка к заказу
}

public record OrderCreatedV3                           // контракт версии 3: amount больше нет
{
    [JsonProperty("id", Required = Required.Always)]   // обязательное поле id
    public string Id { get; init; } = "";              // идентификатор заказа
    [JsonProperty("note")]                             // необязательное поле
    public string? Note { get; init; }                 // заметка
}
