// Сага как конечный автомат на MassTransit: то же, что в CompensationProbe, но «как в проде».
// Стенд главы 38: состояние саги в базе, шаги через команды и события, откат компенсацией.
using MassTransit;                                                    // шина, StateMachine и SagaRepository
using Microsoft.EntityFrameworkCore;                                  // DbContext для состояния саги
using Microsoft.Extensions.DependencyInjection;                       // DI-контейнер
using Microsoft.Extensions.Logging;                                   // логи MassTransit
using SagaDemo;                                                       // типы саги из Saga.cs

var fails = 0;                                                        // расхождений
var total = 0;                                                        // проверок

void Check(string name, bool ok, string got)                          // печать проверки
{
    total++;                                                          // ещё одна
    Console.WriteLine((ok ? "ok     | " : "ПРОВАЛ | ") + name + " | " + got); // результат
    if (!ok) fails++;                                                 // расхождение
}

var services = new ServiceCollection();                               // DI-контейнер, как в реальном приложении
services.AddLogging(b => b.AddConsole().SetMinimumLevel(LogLevel.Error)); // логи MassTransit: только ошибки
services.AddDbContext<OrderSagaDbContext>(o => o.UseSqlite("Data Source=data/saga.db")); // база состояния саги
services.AddMassTransit(x =>                                          // регистрация шины и участников
{
    x.AddSagaStateMachine<OrderStateMachine, OrderState>()            // сага — конечный автомат
        .EntityFrameworkRepository(r =>                               // состояние саги живёт в базе, а не в памяти
        {
            r.ConcurrencyMode = ConcurrencyMode.Optimistic;           // оптимистичная блокировка по версии строки
            r.AddDbContext<DbContext, OrderSagaDbContext>((_, builder) =>
                builder.UseSqlite("Data Source=data/saga.db"));       // та же база, что у приложения
        });
    x.AddConsumer<PaymentConsumer>();                                 // «сервис платежей»
    x.AddConsumer<StockConsumer>();                                   // «сервис склада»
    x.AddConsumer<ShippingConsumer>();                                // «сервис отгрузки»
    x.AddConsumer<Observer>();                                        // наблюдатель: пишет журнал
    x.UsingInMemory((context, cfg) =>                                 // транспорт в памяти: стенду не нужен брокер
    {
        cfg.ConfigureEndpoints(context);                              // эндпоинты по именам потребителей
    });
});

var provider = services.BuildServiceProvider(true);                   // собираем контейнер
var busControl = provider.GetRequiredService<IBusControl>();          // управление шиной
await busControl.StartAsync();                                        // старт
try
{
    using var scope = provider.CreateScope();                         // область видимости, как у HTTP-запроса
    var db = scope.ServiceProvider.GetRequiredService<OrderSagaDbContext>(); // база состояния саги в этой области
    await db.Database.EnsureCreatedAsync();                          // схема саги и outbox
    var bus = provider.GetRequiredService<IBus>();                    // публикация сообщений

    async Task<bool> WaitFor(Func<bool> condition, int ms = 15000)    // ждём условие, но не дольше таймаута
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();             // таймер
        while (sw.ElapsedMilliseconds < ms)                           // пока время не вышло
        {
            if (condition()) return true;                             // условие выполнено
            await Task.Delay(50);                                     // пауза перед следующей проверкой
        }
        return condition();                                           // последняя проверка после таймаута
    }

    // ── Сценарий 1: склад в наличии — процесс проходит целиком ────────────────────────
    Journal.Clear();                                                  // чистый журнал
    var ok = Guid.NewGuid();                                          // идентификатор заказа
    StockDb.Available["A-1"] = true;                                  // товар есть на складе
    await bus.Publish(new OrderPlaced(ok, "A-1", 100m));              // старт саги
    await WaitFor(() => Journal.Snapshot().Contains("final:completed")); // ждём финального события
    var success = Journal.Chain();                                     // вся цепочка сообщений
    Check("успешный заказ проходит все шаги по порядку",
          success == "payment:taken, stock:reserved, shipping:shipped, final:completed", success);
    var state = await db.Sagas.AsNoTracking()                         // состояние саги из базы
        .Where(s => s.CorrelationId == ok).Select(s => s.CurrentState).FirstOrDefaultAsync(); // только поле состояния
    Check("состояние саги хранится в базе и завершается в Final",
          state == "Final", "CurrentState: " + (state ?? "нет строки"));

    // ── Сценарий 2: склад отказал — сага откатывает то, что успела ────────────────────
    Journal.Clear();                                                  // чистый журнал
    var bad = Guid.NewGuid();                                         // идентификатор заказа
    StockDb.Available["B-2"] = false;                                 // товара нет
    await bus.Publish(new OrderPlaced(bad, "B-2", 100m));             // старт саги
    await WaitFor(() => Journal.Snapshot().Contains("final:cancelled")); // ждём отмены
    var failed = Journal.Chain();                                      // цепочка с компенсацией
    Check("отказ склада запускает компенсацию: возврат денег и отмена заказа",
          failed == "payment:taken, stock:rejected, payment:refunded, final:cancelled", failed);
    var kept = await db.Sagas.AsNoTracking()                          // данные, сохранённые между шагами
        .Where(s => s.CorrelationId == bad).Select(s => s.Amount).FirstOrDefaultAsync(); // сумма из состояния
    Check("состояние саги помнит данные между шагами", kept == 100m, "Amount: " + kept);
}
finally
{
    await busControl.StopAsync();                                     // останавливаем шину
}

Console.WriteLine($"\nПроверок: {total}, расхождений: {fails}");        // итог
return fails == 0 ? 0 : 1;                                            // код возврата
