using System.Text;                                     // Encoding.UTF8 — тело сообщения в байты
using RabbitMQ.Client;                                 // ConnectionFactory, IChannel, BasicProperties
using RabbitMQ.Client.Events;                          // AsyncEventingBasicConsumer — потребитель

var factory = new ConnectionFactory { HostName = "localhost", UserName = "guest", Password = "guest" };  // локальный rmq
var mode = args.Length > 0 ? args[0] : "shovel-seed";  // какой опыт запускаем

if (mode == "shovel-seed")                             // кладём 5 «упавших» сообщений в q.dead
{
    await using var conn = await factory.CreateConnectionAsync();   // соединение
    await using var ch = await conn.CreateChannelAsync();           // канал
    await ch.QueueDeclareAsync("q.dead", durable: true, exclusive: false, autoDelete: false);  // очередь «мертвых»
    await ch.QueueDeclareAsync("q.work", durable: true, exclusive: false, autoDelete: false);  // рабочая очередь
    await ch.QueuePurgeAsync("q.dead");                            // чистим перед опытом
    for (int i = 1; i <= 5; i++)                                   // пять сообщений
    {
        var props = new BasicProperties { Persistent = true };     // сохранять на диск
        await ch.BasicPublishAsync(exchange: "", routingKey: "q.dead", mandatory: false,
            basicProperties: props, body: Encoding.UTF8.GetBytes($"job-{i}"));  // тело job-N
    }
    Console.WriteLine("seed: в q.dead положили 5 сообщений (job-1 … job-5)");   // что сделали
    return;
}

if (mode == "drain-work")                              // читаем всё из q.work и печатаем тела
{
    await using var conn = await factory.CreateConnectionAsync();   // соединение
    await using var ch = await conn.CreateChannelAsync();           // канал
    int count = 0;                                                 // сколько прочитали
    while (true)                                                   // до пустой очереди
    {
        var got = await ch.BasicGetAsync("q.work", autoAck: true); // забрать одно сообщение
        if (got is null) break;                                    // пусто — конец
        Console.WriteLine($"work: {Encoding.UTF8.GetString(got.Body.Span)}");  // тело сообщения
        count++;                                                   // счётчик
    }
    Console.WriteLine($"drain-work: всего {count}");                // итог
    return;
}

if (mode == "stuck")                                   // потребитель с prefetch 10, который не подтверждает
{
    await using var conn = await factory.CreateConnectionAsync();   // соединение
    await using var ch = await conn.CreateChannelAsync();           // канал
    await ch.QueueDeclareAsync("q.stuck", durable: true, exclusive: false, autoDelete: false);  // очередь опыта
    await ch.QueuePurgeAsync("q.stuck");                           // чистим от прошлых запусков
    for (int i = 1; i <= 12; i++)                                  // 12 сообщений
    {
        await ch.BasicPublishAsync(exchange: "", routingKey: "q.stuck", mandatory: false,
            basicProperties: new BasicProperties { Persistent = true },
            body: Encoding.UTF8.GetBytes($"stuck-{i}"));           // тело stuck-N
    }
    await ch.BasicQosAsync(prefetchSize: 0, prefetchCount: 10, global: false);  // окно 10 неподтверждённых
    int received = 0;                                              // сколько доставил брокер
    var consumer = new AsyncEventingBasicConsumer(ch);             // потребитель
    consumer.ReceivedAsync += (_, ea) =>                           // на каждое доставленное сообщение
    {
        received++;                                                // считаем
        Console.WriteLine($"stuck: получил {Encoding.UTF8.GetString(ea.Body.Span)}, ack НЕ отправляем");  // и не подтверждаем
        return Task.CompletedTask;                                 // обработчик завершён
    };
    string tag = await ch.BasicConsumeAsync("q.stuck", autoAck: false, consumer);  // старт потребления
    Console.WriteLine($"stuck: потребитель {tag} подписан, ждём 7 с");              // покажем тег
    await Task.Delay(7000);                                        // 7 с «висим»: 10 неподтверждённых
    Console.WriteLine($"stuck: итог получено={received}, подтверждено=0, закрываемся");  // не подтверждали ничего
    await ch.BasicCancelAsync(tag);                                // отписаться
    return;
}

if (mode == "leak")                                    // утечка: 300 каналов созданы и не закрыты
{
    await using var conn = await factory.CreateConnectionAsync();   // одно соединение
    var opened = new List<IChannel>();                             // чтобы каналы не собрал GC до замеров
    for (int i = 0; i < 300; i++)                                  // 300 операций «создать канал»
    {
        opened.Add(await conn.CreateChannelAsync());               // канал не закрываем — утечка
    }
    Console.WriteLine($"leak: открыто каналов={opened.Count}, ждём 6 с");  // держим соединение открытым
    await Task.Delay(6000);                                        // run.sh в это время читает list_channels
    Console.WriteLine("leak: закрываем соединение (каналы исчезнут вместе с ним)");  // обрыв связи
    return;
}

if (mode == "leak-fixed")                              // то же, но канал на операцию закрывается
{
    await using var conn = await factory.CreateConnectionAsync();   // одно соединение на процесс
    for (int i = 0; i < 300; i++)                                  // 300 операций
    {
        await using var ch = await conn.CreateChannelAsync();      // канал живёт одну операцию
        await ch.QueueDeclareAsync("q.work", durable: true, exclusive: false, autoDelete: false);  // операция
    }
    Console.WriteLine("leak-fixed: 300 каналов созданы и закрыты, держим соединение 6 с");  // итог
    await Task.Delay(6000);                                        // даём run.sh посчитать каналы
    return;
}
