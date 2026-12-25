using KafkaFlow;                                       // AddKafka, IMessageHandler, IMessageContext
using KafkaFlow.Producers;                             // IProducerAccessor — доступ к продюсерам
using KafkaFlow.Retry;                                 // RetrySimple — middleware повторов
using KafkaFlow.Serializer;                            // JsonCoreSerializer, JsonCoreDeserializer
using Microsoft.Extensions.DependencyInjection;        // GetRequiredService
using Microsoft.Extensions.Hosting;                    // Host

var builder = Host.CreateApplicationBuilder();         // хост с DI
builder.Services.AddKafkaFlowHostedService(kafka => kafka  // hosted service: шина стартует вместе с хостом
    .UseConsoleLog()                                   // логи в консоль
    .AddCluster(cluster => cluster                     // кластер
        .WithBrokers(new[] { "localhost:29093" })      // брокер стенда kafka-outbox
        .CreateTopicIfNotExists("orders.flow", 3, 1)   // топик: 3 партиции, 1 реплика
        .AddProducer("flow-producer", producer => producer          // продюсер по имени
            .DefaultTopic("orders.flow")               // топик по умолчанию
            .AddMiddlewares(m => m.AddSerializer<JsonCoreSerializer>()))  // сериализация JSON
        .AddConsumer(consumer => consumer              // потребитель
            .Topic("orders.flow")                      // какой топик читать
            .WithGroupId("flow-workers")               // группа потребителей
            .WithBufferSize(100)                       // размер буфера сообщений
            .WithWorkersCount(2)                       // два воркера на группу
            .AddMiddlewares(middlewares => middlewares // цепочка middleware
                .AddDeserializer<JsonCoreDeserializer>()   // десериализация JSON
                .RetrySimple(r => r.HandleAnyException().TryTimes(2).WithTimeBetweenTriesPlan(  // 2 повтора
                    TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200)))
                .AddTypedHandlers(h => h.AddHandler<OrderFlowHandler>())))));  // типизированный обработчик
using var host = builder.Build();                      // собрать хост
await host.StartAsync();                               // старт: KafkaFlow поднимает конвейеры

var producer = host.Services.GetRequiredService<IProducerAccessor>()  // доступ к продюсерам
    .GetProducer("flow-producer");                     // наш продюсер
await producer.ProduceAsync("orders.flow", "order-1", new OrderEvent("order-1", 100));  // ключ + событие
Console.WriteLine("publish: OrderEvent order-1 отправлен");
await Task.Delay(4000);                                // ждём обработку и повторы
await host.StopAsync();                                // остановка хоста

public sealed record OrderEvent(string Id, int Amount);   // контракт события

public sealed class OrderFlowHandler : IMessageHandler<OrderEvent>   // типизированный обработчик
{
    private static int _attempts;                      // номер попытки в этом процессе
    public Task Handle(IMessageContext context, OrderEvent message)   // вызывается на каждое сообщение
    {
        int attempt = Interlocked.Increment(ref _attempts);          // считаем попытки
        Console.WriteLine($"handler: попытка {attempt}, partition={context.ConsumerContext.Partition}, " +
                          $"offset={context.ConsumerContext.Offset}, id={message.Id}, amount={message.Amount}");
        if (attempt == 1) throw new InvalidOperationException("первая попытка падает (стенд)");  // middleware повторит
        Console.WriteLine("handler: обработано");      // вторая попытка успешна
        return Task.CompletedTask;                     // готово
    }
}
