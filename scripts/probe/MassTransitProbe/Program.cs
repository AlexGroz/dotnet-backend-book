using System.Text;                                     // Encoding.UTF8 — чтение заголовков
using MassTransit;                                      // AddMassTransit, IConsumer, IPublishEndpoint, UseMessageRetry
using Microsoft.EntityFrameworkCore;                   // AddDbContext, UseNpgsql
using Microsoft.Extensions.DependencyInjection;        // ServiceCollection, AddMassTransit
using Microsoft.Extensions.Hosting;                     // Host
using MassTransitProbe;                                 // типы консьюмеров и контракт события
using RabbitMQ.Client;                                 // прямое чтение очереди *_error

var mode = args.Length > 0 ? args[0] : "pubsub";       // pubsub | failing | faultread | outbox-config

if (mode is "pubsub" or "failing")                     // брокер, консьюмер и публикация события
{
    var builder = Host.CreateApplicationBuilder();     // хост с DI
    builder.Services.AddMassTransit(x =>               // регистрация MassTransit
    {
        if (mode == "pubsub") x.AddConsumer<OrderConsumer>();      // успешный консьюмер
        else x.AddConsumer<FailingConsumer>();                     // консьюмер, который всегда падает
        x.UsingRabbitMq((context, cfg) =>              // транспорт — RabbitMQ
        {
            cfg.Host("localhost", "/", h => { h.Username("guest"); h.Password("guest"); });  // локальный rmq
            cfg.UseMessageRetry(r => r.Immediate(2));   // 3 попытки: первая и 2 повтора подряд
            cfg.ConfigureEndpoints(context);            // очереди и обменники по потребителям
        });
    });
    using var host = builder.Build();                  // собрать хост
    await host.StartAsync();                           // старт: MassTransit создаёт топологию
    var bus = host.Services.GetRequiredService<IBus>();  // шина
    await bus.Publish(new OrderPlaced(Guid.NewGuid(), 100));  // опубликовать событие
    Console.WriteLine("publish: OrderPlaced отправлен");  // отметка о публикации
    await Task.Delay(mode == "pubsub" ? 2000 : 7000);  // ждём обработку (и повторы при падении)
    await host.StopAsync();                            // остановка хоста
    return;
}

if (mode == "faultread")                               // читаем *_error и печатаем заголовки ошибки
{
    var queue = args.Length > 1 ? args[1] : "OrderPlaced_error";   // имя очереди ошибок
    var factory = new ConnectionFactory { HostName = "localhost", UserName = "guest", Password = "guest" };
    await using var conn = await factory.CreateConnectionAsync();  // соединение с брокером
    await using var ch = await conn.CreateChannelAsync();          // канал
    var got = await ch.BasicGetAsync(queue, autoAck: true);        // одно сообщение из очереди ошибок
    if (got is null) { Console.WriteLine($"faultread: {queue} пуста"); return; }  // пусто — так и скажем
    Console.WriteLine($"faultread: queue={queue}");                // откуда прочитали
    foreach (var h in got.BasicProperties.Headers ?? new Dictionary<string, object?>())  // все заголовки
    {
        string text = h.Value is byte[] bytes ? Encoding.UTF8.GetString(bytes) : $"{h.Value}";  // байты — в текст
        Console.WriteLine($"faultread: {h.Key} = {text}");  // ключ = значение
    }
    return;
}

if (mode == "outbox-config")                           // только регистрация EF Outbox, без запуска брокера
{
    var services = new ServiceCollection();            // DI-контейнер
    ConfigureOutbox(services);                         // та самая конфигурация из главы
    Console.WriteLine($"outbox-config: сервисов в контейнере={services.Count}");  // проверили регистрацию
    return;
}

static void ConfigureOutbox(IServiceCollection services)  // конфигурация встроенного EF Outbox
{
    services.AddDbContext<ShopDbContext>(o =>          // контекст EF Core поверх PostgreSQL
        o.UseNpgsql("Host=localhost;Database=shop;Username=postgres;Password=postgres"));  // строка подключения
    services.AddMassTransit(x =>                       // MassTransit поверх того же контекста
    {
        x.AddEntityFrameworkOutbox<ShopDbContext>(o => // встроенный transactional outbox
        {
            o.UsePostgres();                           // диалект SQL для PostgreSQL
            o.UseBusOutbox();                          // Publish пишет в outbox в транзакции бизнес-кода
        });
        x.UsingRabbitMq((context, cfg) => cfg.ConfigureEndpoints(context));  // транспорт и эндпоинты
    });
}

namespace MassTransitProbe                                      // пространство имён обязательно: без него MassTransit не строит URN
{
    public sealed class OrderConsumer : IConsumer<OrderPlaced>        // обычный потребитель события
    {
        public Task Consume(ConsumeContext<OrderPlaced> context)      // вызывается на каждое сообщение
        {
            Console.WriteLine($"consumer: получил OrderPlaced id={context.Message.Id} amount={context.Message.Amount}");
            return Task.CompletedTask;                                // успешно обработали
        }
    }

    public sealed class FailingConsumer : IConsumer<OrderPlaced>      // потребитель, который всегда падает
    {
        private static int _attempts;                                 // номер попытки в этом процессе
        public Task Consume(ConsumeContext<OrderPlaced> context)      // каждая попытка — новый вызов
        {
            int attempt = Interlocked.Increment(ref _attempts);       // считаем попытки
            Console.WriteLine($"failing-consumer: попытка {attempt} → бросаем исключение");  // видно все попытки
            throw new InvalidOperationException("обработчик всегда падает (стенд)");  // исключение → повтор → error
        }
    }

    public record OrderPlaced(Guid Id, int Amount);                   // контракт события

    public sealed class ShopDbContext(DbContextOptions<ShopDbContext> options) : DbContext(options);  // контекст для outbox
}
