// Стенд главы «Наблюдатель»: event и подписки в C#, список обработчиков из DI,
// MediatR INotification и главная ловушка — публикация доменного события до SaveChanges.
// Каждая проверка печатает "ok | что проверяли | что получилось"; расхождение меняет код возврата.
using System.Runtime.CompilerServices;                 // MethodImpl: JIT не «продлевает жизнь» локальной переменной
using MediatR;                                         // INotification, INotificationHandler, IPublisher
using Microsoft.EntityFrameworkCore;                   // DbContext, SaveChanges, DbUpdateException
using Microsoft.Extensions.DependencyInjection;        // ServiceCollection, scope, IEnumerable<T> из контейнера

var fail = 0;                                          // сколько проверок не сошлось
var total = 0;                                         // сколько проверок всего
void Check(string name, bool ok, string got)           // единый формат вывода любой проверки
{
    total++;                                           // ещё одна проверка
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} | {name} | {got}"); // печатаем результат строкой
    if (!ok) fail++;                                   // расхождение попадёт в код возврата
}

Console.WriteLine("== чистый C#: event, подписка, отписка, утечка ==");

var order = new Order { Total = 1500m };               // заказ из главы
var calls = new List<string>();                        // журнал реакций
order.Paid += (_, sum) => calls.Add($"email:{sum}");   // подписчик 1: письмо с суммой
order.Paid += (_, _) => calls.Add("stock");            // подписчик 2: склад
order.Paid += (_, _) => calls.Add("analytics");        // подписчик 3: аналитика
order.Pay();                                           // одно событие — три реакции
Check("event: одно событие — все подписчики в порядке подписки", // порядок = порядок +=, но полагаться на него нельзя
    string.Join(" > ", calls) == "email:1500 > stock > analytics", // ожидаемый журнал
    string.Join(" > ", calls));                        // фактический журнал

calls.Clear();                                         // чистим журнал
EventHandler<decimal> extraHandler = (_, _) => calls.Add("extra"); // четвёртый подписчик, заведён в переменную
order.Paid += extraHandler;                            // подписались
order.Paid -= extraHandler;                            // и сразу отписались
order.Pay();                                           // смотрим, кого вызвали
Check("event: -= снимает подписчика",                  // отписка работает парой к +=
    calls.Count == 3 && !calls.Contains("extra"),      // три подписчика из первого блока, четвёртого нет
    string.Join(", ", calls));                         // печатаем журнал

var weakAfter = SubscribeUnsubscribeAndDrop();         // подписались, отписались и выбросили ссылку
for (var i = 0; i < 3; i++)                            // сбор несколько раз: финализатор мог «воскресить» объект
{
    GC.Collect();                                      // просим собрать мусор
    GC.WaitForPendingFinalizers();                     // дожидаемся финализаторов
}
Check("утечка: после -= подписчик собирается GC",      // без отписки он был бы жив до конца издателя
    !weakAfter.IsAlive && PriceCache.SubscriberCount == 0, // объект собран, список издателя пуст
    $"IsAlive={weakAfter.IsAlive}, подписчиков={PriceCache.SubscriberCount}"); // что увидели

var weak = SubscribeAndDrop();                         // подписались и выбросили ссылку на подписчика
for (var i = 0; i < 3; i++)                            // тот же сбор
{
    GC.Collect();                                      // просим собрать мусор
    GC.WaitForPendingFinalizers();                     // дожидаемся финализаторов
}
Check("утечка: подписанный объект жив, пока жив издатель", // событие долгоживущего издателя держит сильную ссылку
    weak.IsAlive && PriceCache.SubscriberCount == 1,   // GC его не собрал
    $"IsAlive={weak.IsAlive}, подписчиков={PriceCache.SubscriberCount}"); // что увидели

[MethodImpl(MethodImplOptions.NoInlining)]             // без этого JIT может держать ссылку до конца вызывающего метода
static WeakReference SubscribeAndDrop()                // подписали и «потеряли» подписчика
{
    var view = new PriceView();                        // подписчик
    PriceCache.Invalidated += view.OnInvalidated;      // долгоживущий издатель держит на него ссылку
    return new WeakReference(view);                    // сильной ссылки больше нет
}

[MethodImpl(MethodImplOptions.NoInlining)]             // то же самое для второго случая
static WeakReference SubscribeUnsubscribeAndDrop()     // подписали, отписали и «потеряли» подписчика
{
    var view = new PriceView();                        // подписчик
    PriceCache.Invalidated += view.OnInvalidated;      // подписка
    PriceCache.Invalidated -= view.OnInvalidated;      // отписка снимает единственную сильную ссылку
    return new WeakReference(view);                    // сильной ссылки больше нет
}

Console.WriteLine("\n== DI: список обработчиков за интерфейсом ==");

var services = new ServiceCollection();                // контейнер для сценария «обработчики из DI»
services.AddSingleton<EventLog>();                     // журнал вызовов — один на стенд
services.AddScoped<IOrderPaidHandler, EmailOnPaid>();  // подписчик 1 — порядок задают строки регистрации
services.AddScoped<IOrderPaidHandler, StockOnPaid>();  // подписчик 2
services.AddScoped<IOrderPaidHandler, AnalyticsOnPaid>(); // подписчик 3
services.AddScoped<PaidOrderService>();                // сервис оплаты, который обходит подписчиков
using var provider = services.BuildServiceProvider(new ServiceProviderOptions
{
    ValidateScopes = true                              // ошибки времени жизни видны сразу
});

using (var scope = provider.CreateScope())             // scope = один запрос
{
    var log = scope.ServiceProvider.GetRequiredService<EventLog>(); // общий журнал
    var svc = scope.ServiceProvider.GetRequiredService<PaidOrderService>(); // сервис со списком обработчиков
    await svc.PayAsync(Guid.NewGuid());                // один раз — три реакции
    Check("DI: IEnumerable<T> отдаёт обработчиков в порядке регистрации", // порядок задают строки AddScoped
        string.Join(" > ", log.Items) == "email > stock > analytics", // ожидаемый журнал
        string.Join(" > ", log.Items));                // фактический журнал
}

var emptyServices = new ServiceCollection();           // контейнер без единого IOrderPaidHandler
emptyServices.AddSingleton<EventLog>();                // журнал всё равно нужен
emptyServices.AddScoped<PaidOrderService>();           // сервис тот же
using var emptyProvider = emptyServices.BuildServiceProvider(); // регистраций обработчиков нет вовсе
using (var scope = emptyProvider.CreateScope())        // отдельный scope
{
    var svc = scope.ServiceProvider.GetRequiredService<PaidOrderService>(); // IEnumerable<IOrderPaidHandler> пуст
    await svc.PayAsync(Guid.NewGuid());                // цикл по пустому списку не выполнится
    var log = scope.ServiceProvider.GetRequiredService<EventLog>(); // журнал
    Check("DI: пустой список обработчиков — не ошибка", // foreach по пустому IEnumerable просто не идёт
        log.Items.Count == 0,                          // никто не вызван
        $"вызовов: {log.Items.Count}");                // печатаем число
}

Console.WriteLine("\n== MediatR: INotification и Publish ==");

var mrServices = new ServiceCollection();              // отдельный контейнер для MediatR-части
mrServices.AddSingleton<EventLog>();                   // журнал
mrServices.AddMediatR(config =>                       // регистрация MediatR
{
    config.RegisterServicesFromAssembly(typeof(OrderPaidMessage).Assembly); // скан сборки: все INotificationHandler
});
using var mrProvider = mrServices.BuildServiceProvider(); // контейнер MediatR-части

using (var scope = mrProvider.CreateScope())           // scope запроса
{
    var log = scope.ServiceProvider.GetRequiredService<EventLog>(); // журнал
    var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>(); // только публикация
    await publisher.Publish(new OrderShipped(Guid.NewGuid())); // уведомление двум обработчикам
    Check("MediatR: Publish доставляет уведомление всем обработчикам", // обработчиков может быть сколько угодно
        log.Items.Count == 2 && log.Items.Contains("email") && log.Items.Contains("audit"), // оба вызваны
        string.Join(", ", log.Items));                 // печатаем журнал
}

using (var scope = mrProvider.CreateScope())           // ещё один scope
{
    var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>(); // Publish
    var caught = "(исключения нет)";                   // сюда попадём, только если Publish всё проглотит
    try
    {
        await publisher.Publish(new FailingNotification()); // единственный обработчик бросает исключение
    }
    catch (InvalidOperationException ex)               // Publish не глотает исключение обработчика
    {
        caught = ex.Message;                           // дословный текст
    }
    Check("MediatR: исключение обработчика уведомления доходит до вызывающего", // «каждый сам за себя» — ручная политика
        caught == "boom",                              // ожидаемый текст
        caught);                                       // фактический текст
}

Console.WriteLine("\n== Доменные события и SaveChanges ==");

Directory.CreateDirectory("data");                      // папка под файл SQLite
var dbPath = Path.Combine("data", "observer.db");       // база стенда
if (File.Exists(dbPath)) File.Delete(dbPath);           // каждый прогон — с чистой базы

var efServices = new ServiceCollection();               // контейнер для сценариев с базой
efServices.AddSingleton<EventLog>();                    // журнал — один на все scope
efServices.AddDbContext<ShopDb>(o => o.UseSqlite($"Data Source={dbPath}")); // контекст EF Core на SQLite
efServices.AddMediatR(config =>                         // MediatR с обработчиком, который читает базу
    config.RegisterServicesFromAssembly(typeof(OrderPaidMessage).Assembly)); // скан сборки
efServices.AddScoped<PaymentService>();                 // сервис оплаты: событие и SaveChanges
using var efProvider = efServices.BuildServiceProvider(new ServiceProviderOptions
{
    ValidateScopes = true                               // ctx/сервис — scoped, ошибки видны сразу
});

using (var init = efProvider.CreateScope())             // scope на создание схемы
{
    init.ServiceProvider.GetRequiredService<ShopDb>().Database.EnsureCreated(); // CREATE TABLE
}

var orderA = Guid.NewGuid();                            // заказ для «сначала Commit, потом Publish»
var orderB = Guid.NewGuid();                            // заказ для «сначала Publish, потом Commit»
var orderC = Guid.NewGuid();                            // заказ для «Publish, а Commit упал»
var occupiedReceipt = Guid.NewGuid();                   // чек, который займёт первичный ключ
using (var scope = efProvider.CreateScope())            // готовим три заказа и чек
{
    var db = scope.ServiceProvider.GetRequiredService<ShopDb>(); // контекст
    db.Orders.AddRange(                                 // три заказа со статусом New
        new Order { Id = orderA, Total = 1500m },      // первый
        new Order { Id = orderB, Total = 2500m },      // второй
        new Order { Id = orderC, Total = 3500m });     // третий
    db.Receipts.Add(new Receipt { Id = occupiedReceipt, OrderId = orderA }); // чек с занятым ключом
    await db.SaveChangesAsync();                        // INSERT всего одним SaveChanges
}

using (var scope = efProvider.CreateScope())            // A: публикация ПОСЛЕ Commit
{
    var log = scope.ServiceProvider.GetRequiredService<EventLog>(); // журнал
    log.Items.Clear();                                  // начинаем с чистого журнала
    var pay = scope.ServiceProvider.GetRequiredService<PaymentService>(); // сервис оплаты
    await pay.PayAfterCommitAsync(orderA);              // 1) SaveChanges, 2) Publish
    Check("после SaveChanges обработчик видит новый статус в базе", // событие описывает уже зафиксированное
        log.Items.Contains("status:Paid"),              // обработчик прочитал Paid из базы
        string.Join(", ", log.Items));                  // журнал
}

using (var scope = efProvider.CreateScope())            // B: публикация ДО Commit
{
    var log = scope.ServiceProvider.GetRequiredService<EventLog>(); // журнал
    log.Items.Clear();                                  // начинаем с чистого журнала
    var pay = scope.ServiceProvider.GetRequiredService<PaymentService>(); // сервис оплаты
    await pay.PayBeforeCommitAsync(orderB);             // 1) Publish, 2) SaveChanges
    Check("до SaveChanges обработчик видит старый статус", // читает из базы ещё New
        log.Items.Contains("status:New"),               // обработчик увидел состояние до фиксации
        string.Join(", ", log.Items));                  // журнал
}

using (var scope = efProvider.CreateScope())            // свежий контекст: что в базе после сценария B
{
    var db = scope.ServiceProvider.GetRequiredService<ShopDb>(); // контекст только на чтение
    var status = await db.Orders.Where(o => o.Id == orderB) // тот же заказ
        .Select(o => o.Status)                          // только колонка Status
        .SingleAsync();                                 // один SQL-запрос
    Check("после SaveChanges в базе всё-таки Paid",     // запись в итоге прошла
        status == OrderStatus.Paid,                     // статус в базе
        status.ToString());                             // печатаем статус
}

using (var scope = efProvider.CreateScope())            // C: публикация ДО Commit, а Commit падает
{
    var log = scope.ServiceProvider.GetRequiredService<EventLog>(); // журнал
    log.Items.Clear();                                  // начинаем с чистого журнала
    var pay = scope.ServiceProvider.GetRequiredService<PaymentService>(); // сервис оплаты
    var error = "(исключения нет)";                     // сюда попадём, если ошибку «проглотили»
    try
    {
        await pay.PayWithFailingSaveAsync(orderC, occupiedReceipt); // Publish, затем SaveChanges с дубликатом ключа
    }
    catch (DbUpdateException ex)                        // ожидаем ошибку базы
    {
        error = ex.GetType().Name;                      // имя типа исключения
    }
    Check("публикация до SaveChanges: Commit упал, а событие уже улетело", // письмо ушло об отменённом изменении
        error == "DbUpdateException" && log.Items.Contains("handled"), // исключение есть, обработчик уже вызван
        $"{error}; журнал: {string.Join(", ", log.Items)}"); // печатаем и ошибку, и журнал
}

using (var scope = efProvider.CreateScope())            // свежий контекст: что в базе после сценария C
{
    var db = scope.ServiceProvider.GetRequiredService<ShopDb>(); // контекст только на чтение
    var status = await db.Orders.Where(o => o.Id == orderC) // тот же заказ
        .Select(o => o.Status)                          // только колонка Status
        .SingleAsync();                                 // один SQL-запрос
    Check("после отката SaveChanges статус в базе не изменился", // UPDATE откатился вместе с INSERT-дубликатом
        status == OrderStatus.New,                      // заказ так и остался New
        status.ToString());                             // печатаем статус
}

Console.WriteLine($"\nвсего проверок: {total}, расхождений: {fail}"); // сводка по стенду
Environment.ExitCode = fail == 0 ? 0 : 1;                              // код возврата: 0 — всё сошлось

// ---------- часть 1: event, подписка, утечка ----------

public enum OrderStatus { New, Paid }                  // статус заказа — тот же, что в главе 7

public sealed class Order                               // издатель события из главы
{
    public Guid Id { get; set; }                        // первичный ключ для EF
    public decimal Total { get; init; }                 // сумма заказа
    public OrderStatus Status { get; private set; }     // сеттер закрыт: статус меняет только метод
    public event EventHandler<decimal>? Paid;           // событие: «я оплачен, вот сумма»

    public void MarkAsPaid() => Status = OrderStatus.Paid; // единственный способ сменить статус

    public void Pay()                                   // оплата: поднимает событие
    {
        Paid?.Invoke(this, Total);                      // ?. — если подписчиков нет, ничего не падает
    }
}

public static class PriceCache                          // «долгоживущий» издатель: живёт всё приложение
{
    public static event EventHandler? Invalidated;      // событие для подписчиков

    public static int SubscriberCount                   // сколько подписчиков держит событие
        => Invalidated?.GetInvocationList().Length ?? 0; // список делегатов внутри события
}

public sealed class PriceView                           // подписчик: вид, который хочет знать об изменениях
{
    public void OnInvalidated(object? sender, EventArgs e) // обработчик события
    {
    }
}

// ---------- часть 2: обработчики из DI ----------

public sealed class EventLog                            // журнал вызовов: куда пишут все подписчики
{
    public List<string> Items { get; } = new();         // общий список строк
}

public sealed record OrderPaidMessage(Guid OrderId);    // событие-конверт для DI-части

public interface IOrderPaidHandler                      // контракт подписчика: одна реакция — один класс
{
    Task HandleAsync(OrderPaidMessage e, CancellationToken ct); // сигнатура одна у всех
}

public sealed class EmailOnPaid(EventLog log) : IOrderPaidHandler // подписчик 1: письмо
{
    public Task HandleAsync(OrderPaidMessage e, CancellationToken ct) // вызывается циклом сервиса
    {
        log.Items.Add("email");                         // отмечаем реакцию
        return Task.CompletedTask;                      // асинхронной работы нет
    }
}

public sealed class StockOnPaid(EventLog log) : IOrderPaidHandler // подписчик 2: склад
{
    public Task HandleAsync(OrderPaidMessage e, CancellationToken ct) // вызывается циклом сервиса
    {
        log.Items.Add("stock");                         // отмечаем реакцию
        return Task.CompletedTask;                      // асинхронной работы нет
    }
}

public sealed class AnalyticsOnPaid(EventLog log) : IOrderPaidHandler // подписчик 3: аналитика
{
    public Task HandleAsync(OrderPaidMessage e, CancellationToken ct) // вызывается циклом сервиса
    {
        log.Items.Add("analytics");                     // отмечаем реакцию
        return Task.CompletedTask;                      // асинхронной работы нет
    }
}

public sealed class PaidOrderService(IEnumerable<IOrderPaidHandler> handlers) // список подписчиков из DI
{
    public async Task PayAsync(Guid orderId)            // оплата: факт + обход всех подписчиков
    {
        var e = new OrderPaidMessage(orderId);          // событие-конверт
        foreach (var handler in handlers)               // порядок = порядок регистрации в DI
            await handler.HandleAsync(e, CancellationToken.None); // одна реакция одного класса
    }
}

public sealed record OrderShipped(Guid OrderId) : INotification; // событие «заказ отправлен» для MediatR

public sealed class EmailOnShipped(EventLog log) : INotificationHandler<OrderShipped> // первый обработчик
{
    public Task Handle(OrderShipped notification, CancellationToken cancellationToken) // вызывается Publish
    {
        log.Items.Add("email");                         // отмечаем реакцию
        return Task.CompletedTask;                      // асинхронной работы нет
    }
}

public sealed class AuditOnShipped(EventLog log) : INotificationHandler<OrderShipped> // второй обработчик
{
    public Task Handle(OrderShipped notification, CancellationToken cancellationToken) // вызывается Publish
    {
        log.Items.Add("audit");                         // отмечаем реакцию
        return Task.CompletedTask;                      // асинхронной работы нет
    }
}

public sealed record FailingNotification : INotification; // уведомление, обработчик которого падает

public sealed class ThrowingHandler : INotificationHandler<FailingNotification> // обработчик-«падение»
{
    public Task Handle(FailingNotification notification, CancellationToken cancellationToken) // вызывается Publish
        => throw new InvalidOperationException("boom"); // исключение должно дойти до вызывающего
}

public sealed record OrderPaidEvent(Guid OrderId) : INotification; // доменное событие «заказ оплачен»

public sealed class StatusReader(IServiceScopeFactory scopes, EventLog log) // обработчик читает базу
    : INotificationHandler<OrderPaidEvent>              // контракт MediatR: уведомление → реакция
{
    public async Task Handle(OrderPaidEvent e, CancellationToken ct) // вызывается Publish
    {
        log.Items.Add("handled");                       // факт вызова — виден в журнале
        using var scope = scopes.CreateScope();         // свой scope: свежий DbContext, чистый трекер
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>(); // контекст только на чтение
        var status = await db.Orders.Where(o => o.Id == e.OrderId) // тот же заказ
            .Select(o => o.Status)                      // только колонка Status
            .SingleAsync(ct);                           // один SQL-запрос
        log.Items.Add($"status:{status}");              // что реально лежит в базе
    }
}

// ---------- часть 4: EF Core и сервис оплаты ----------

public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options) // контекст стенда
{
    public DbSet<Order> Orders => Set<Order>();         // таблица заказов
    public DbSet<Receipt> Receipts => Set<Receipt>();   // таблица чеков
}

public sealed class Receipt                            // чек: нужен, чтобы занять ключ и уронить SaveChanges
{
    public Guid Id { get; set; }                        // первичный ключ
    public Guid OrderId { get; set; }                   // к какому заказу относится
}

public sealed class PaymentService(ShopDb db, IPublisher publisher) // сервис оплаты: событие + MediatR
{
    public async Task PayAfterCommitAsync(Guid orderId) // правильный порядок: сначала фиксация
    {
        var order = await db.Orders.SingleAsync(o => o.Id == orderId); // загружаем заказ
        order.MarkAsPaid();                             // правило живёт в сущности
        await db.SaveChangesAsync();                    // 1) COMMIT
        await publisher.Publish(new OrderPaidEvent(orderId)); // 2) Publish: обработчики видят Paid
    }

    public async Task PayBeforeCommitAsync(Guid orderId) // ловушка: публикация до фиксации
    {
        var order = await db.Orders.SingleAsync(o => o.Id == orderId); // загружаем заказ
        order.MarkAsPaid();                             // меняем статус в памяти
        await publisher.Publish(new OrderPaidEvent(orderId)); // 1) обработчики видят ещё New
        await db.SaveChangesAsync();                    // 2) COMMIT уже после публикации
    }

    public async Task PayWithFailingSaveAsync(Guid orderId, Guid occupiedReceiptId) // публикация + откат
    {
        var order = await db.Orders.SingleAsync(o => o.Id == orderId); // загружаем заказ
        order.MarkAsPaid();                             // статус Paid в памяти
        await publisher.Publish(new OrderPaidEvent(orderId)); // событие уже улетело
        db.Receipts.Add(new Receipt { Id = occupiedReceiptId, OrderId = orderId }); // дубликат ключа
        await db.SaveChangesAsync();                    // бросает DbUpdateException: откатывается всё
    }
}





