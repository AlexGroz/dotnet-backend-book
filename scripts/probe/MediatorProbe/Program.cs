// Стенд главы «Mediator и CQRS»: сначала свой посредник на чистом C#, потом MediatR,
// затем CQRS в одном процессе — запись через EF Core, чтение через Dapper по тому же файлу SQLite.
// Каждая проверка печатает "ok | что проверяли | что получилось"; расхождение меняет код возврата.
using Dapper;                                          // QueryAsync — обычный SQL на стороне чтения
using MediatR;                                         // Send, Publish, IPipelineBehavior
using MediatR.Pipeline;                                // IRequestExceptionHandler живёт в этом пространстве имён
using Microsoft.Data.Sqlite;                           // SqliteConnection — соединение для Dapper
using Microsoft.EntityFrameworkCore;                   // DbContext, SaveChanges, ToQueryString
using Microsoft.Extensions.DependencyInjection;        // ServiceCollection, BuildServiceProvider, CreateScope

var fail = 0;                                          // сколько проверок не сошлось
var total = 0;                                         // сколько проверок всего
void Check(string name, bool ok, string got)           // единый формат вывода любой проверки
{
    total++;                                           // ещё одна проверка
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} | {name} | {got}"); // печатаем результат строкой
    if (!ok) fail++;                                   // расхождение попадёт в код возврата
}

Console.WriteLine("== чистый C#: посредник на словаре и рефлексии ==");

var trace = new List<string>();                        // журнал: кто и в каком порядке вызвался
var registry = new HandlerRegistry([                   // регистрация обработчиков — обычные объекты
    new DoubleHandler(trace),                          // обработчик запроса Double
    new WithdrawHandler(trace)                         // обработчик запроса Withdraw
]);
var pipeline = new Pipeline(trace)                     // пайплайн поведений вокруг обработчика
    .Use((request, next) =>                            // первое поведение — логирование
    {
        trace.Add("log:in");                           // запись до вызова следующего звена
        var result = next(request);                    // вызов следующего звена
        trace.Add("log:out");                          // запись после вызова
        return result;                                 // результат не меняем
    })
    .Use((request, next) =>                            // второе поведение — проверка
    {
        trace.Add("validate");                         // отмечаем проверку
        return next(request);                          // всё валидно — идём дальше
    });

var doubled = pipeline.Send(registry, new Double(21)); // отправляем запрос через пайплайн
Check("чистый C#: обработчик найден по типу запроса",  // диспетчеризация по типу, а не по имени класса
    (int)doubled! == 42,                               // обработчик удвоил число
    doubled!.ToString()!);                             // печатаем результат
Check("чистый C#: поведения идут в порядке регистрации", // log входит первым, выходит последним
    string.Join(" > ", trace) == "log:in > validate > handler > log:out", // ожидаемая цепочка
    string.Join(" > ", trace));                        // фактическая цепочка

trace.Clear();                                         // чистим журнал
var strict = new Pipeline(trace)                       // пайплайн с поведением-стражем
    .Use((request, next) => request is Withdraw { Amount: > 100m } // крупное списание не пропускаем
        ? 0m                                           // возвращаем «заглушку» без вызова обработчика
        : next(request));                              // мелкое — пропускаем дальше
var blocked = strict.Send(registry, new Withdraw(500m)); // крупное списание
Check("чистый C#: поведение может не пустить к обработчику", // короткое замыкание цепочки
    (decimal)blocked! == 0m && !trace.Contains("handler"), // обработчик не вызывался
    string.Join(" > ", trace));                        // печатаем журнал

string missing;                                        // текст исключения для неизвестного запроса
try
{
    pipeline.Send(registry, new Unknown());            // такого обработчика нет
    missing = "(исключения нет)";                      // сюда попасть не должны
}
catch (HandlerNotFoundException ex)                    // ожидаем понятную ошибку
{
    missing = ex.Message;                              // дословный текст
}
Check("чистый C#: неизвестный запрос падает понятно",  // иначе получили бы NullReferenceException
    missing.Contains("Unknown"),                       // в тексте есть тип запроса
    missing);                                          // полный текст ошибки

var bus = new NotificationBus([                        // подписчики на уведомления
    new EmailSubscriber(),                             // пишет письмо
    new SmsSubscriber(),                               // отправляет SMS
    new AuditSubscriber()                              // пишет в аудит
]);
Check("чистый C#: уведомление уходит всем подписчикам", // веерная рассылка без возврата значения
    bus.Publish(new OrderPlaced("A-1")) == 3,          // три подписчика получили событие
    "3 подписчика");                                   // печатаем количество


Console.WriteLine("\n== MediatR: тот же сценарий на библиотеке ==");

Directory.CreateDirectory("data");                     // папка под файл SQLite
var dbPath = Path.Combine("data", "shop.db");          // один файл на запись и на чтение
var services = new ServiceCollection();                // контейнер для MediatR и EF Core
services.AddDbContext<ShopDb>(options =>               // запись в CQRS — EF Core
    options.UseSqlite($"Data Source={dbPath}"));       // тот же файл, что читает Dapper
services.AddMediatR(config =>                          // регистрация MediatR
{
    config.RegisterServicesFromAssembly(typeof(Pipeline).Assembly); // скан обработчиков в этой сборке
    config.AddOpenBehavior(typeof(AuditBehavior<,>));  // первое поведение — самое внешнее
    config.AddOpenBehavior(typeof(ValidateBehavior<,>)); // второе поведение — внутри аудита
});
using var provider = services.BuildServiceProvider(new ServiceProviderOptions
{
    ValidateScopes = true                              // ошибки времени жизни видны сразу
});
using var scope = provider.CreateScope();              // scope на всё приложение стенда
using (var startupScope = provider.CreateScope())      // отдельный scope «на старте приложения»
{
    startupScope.ServiceProvider.GetRequiredService<ShopDb>()
        .Database.EnsureCreated();                      // создаём схему в файле SQLite
}

var mediator = scope.ServiceProvider.GetRequiredService<IMediator>(); // одна точка входа

MediatRTrace.Items.Clear();                                  // чистим журнал вызовов
var orderId = await mediator.Send(new CreateOrder("alice", 250m)); // команда: создать заказ
Check("MediatR: Send находит обработчик по типу запроса", // диспетчеризация по типу
    orderId != Guid.Empty,                             // обработчик вернул новый идентификатор
    orderId.ToString());                               // печатаем идентификатор
Check("MediatR: поведения идут в порядке регистрации", // первое зарегистрированное — снаружи
    string.Join(" > ", MediatRTrace.Items) == "audit:in > validate > handler > audit:out", // ожидаемая цепочка
    string.Join(" > ", MediatRTrace.Items));                 // фактическая цепочка

MediatRTrace.Items.Clear();                                  // чистим журнал вызовов
var rejected = await mediator.Send(new CreateOrder("bob", 0m)); // сумма 0 — валидация не пропустит
Check("MediatR: поведение отменяет обработку",         // валидация живёт в пайплайне, а не в обработчике
    !MediatRTrace.Items.Contains("handler") &&               // обработчик не вызван
    string.Join(" > ", MediatRTrace.Items) == "audit:in > validate", // аудит:in был, audit:out — уже нет
    string.Join(" > ", MediatRTrace.Items));                 // печатаем журнал
Check("MediatR: IRequestExceptionHandler подменяет ответ", // исключение превращается в значение
    rejected == Guid.Empty,                            // обработчик исключения вернул Guid.Empty
    rejected.ToString());                              // печатаем результат

string propagated;                                     // текст исключения из обработчика
try
{
    await mediator.Send(new FailCommand());            // у FailCommand нет обработчика исключений
    propagated = "(исключения нет)";                   // сюда попасть не должны
}
catch (ArgumentException ex)                           // исключение доходит до вызывающего
{
    propagated = ex.Message;                           // дословный текст
}
Check("MediatR: исключение обработчика доходит до вызывающего", // MediatR не глотает и не ретраит
    propagated == "boom",                              // ожидаемый текст
    propagated);                                       // фактический текст

Console.WriteLine("\n== MediatR: уведомления (веер событий) ==");

NotificationTrace.Items.Clear();                             // чистим журнал уведомлений
await mediator.Publish(new OrderShipped(orderId));     // публикуем событие двум обработчикам
Check("MediatR: Publish отдаёт событие всем обработчикам", // обработчиков может быть сколько угодно
    NotificationTrace.Items.Count == 2,                      // оба обработчика вызвались
    string.Join(", ", NotificationTrace.Items));             // печатаем порядок вызовов

var stopwatch = System.Diagnostics.Stopwatch.StartNew(); // замер на последовательность
await mediator.Publish(new SlowNotification());        // два обработчика со задержкой по 100 мс
stopwatch.Stop();                                      // останавливаем замер
Check("MediatR: Publish вызывает обработчики по очереди", // второй стартует после первого
    stopwatch.ElapsedMilliseconds >= 200,              // ~200 мс вместо ~100 мс при параллели
    $"{stopwatch.ElapsedMilliseconds} мс на две задержки по 100 мс"); // печатаем замер

Console.WriteLine("\n== MediatR: что важно знать про регистрацию ==");

var handler1 = scope.ServiceProvider.GetRequiredService<IRequestHandler<CreateOrder, Guid>>(); // первый resolve
var handler2 = scope.ServiceProvider.GetRequiredService<IRequestHandler<CreateOrder, Guid>>(); // второй resolve
Check("MediatR: обработчики регистрируются transient", // поэтому обработчик не хранит состояние
    !ReferenceEquals(handler1, handler2),              // каждый resolve — новый экземпляр
    handler1.GetType().Name);                          // печатаем тип обработчика
Check("MediatR: ISender и IPublisher — отдельные контракты", // можно внедрить только то, что нужно
    scope.ServiceProvider.GetService<ISender>() is not null && scope.ServiceProvider.GetService<IPublisher>() is not null, // оба есть
    "ISender + IPublisher");                            // печатаем, что нашли

Console.WriteLine("\n== CQRS: запись через EF Core, чтение через Dapper ==");

using (var connection = new SqliteConnection($"Data Source={dbPath}")) // отдельное соединение на чтение
{
    var rows = (await connection.QueryAsync<OrderRow>( // обычный SQL, без ORM
        "select Customer, Total from Orders where Customer = @Customer", // только нужные колонки
        new { Customer = "alice" })).ToList();         // параметр передаётся объектом
    Check("CQRS: Dapper читает то, что записал EF Core", // две модели доступа к одной базе
        rows.Count == 1 && rows[0].Total == 250m,      // одна строка с ожидаемой суммой
        $"строк: {rows.Count}, Total={rows[0].Total}"); // печатаем результат
}

using var readScope = provider.CreateScope();          // отдельный scope под чтение
var readDb = readScope.ServiceProvider.GetRequiredService<ShopDb>(); // свежий DbContext: трекер пуст
var noTracking = readDb.Orders.AsNoTracking().ToList(); // чтение без отслеживания изменений
var afterNoTracking = readDb.ChangeTracker.Entries().Count(); // трекер должен остаться пустым
var tracked = readDb.Orders.ToList();              // обычное чтение — с отслеживанием
var afterTracked = readDb.ChangeTracker.Entries().Count(); // теперь записи в трекере есть
Check("EF Core: AsNoTracking не оставляет записей в трекере", // меньше памяти и быстрее на чтении
    afterNoTracking == 0 && afterTracked > 0,      // сравнение двух режимов
    $"без трекинга {afterNoTracking}, с трекингом {afterTracked}"); // печатаем оба счётчика
var sql = readDb.Orders.Where(o => o.Customer == "alice").ToQueryString(); // SQL, который построил EF Core
Check("EF Core: ToQueryString показывает готовый SQL", // запрос видно до выполнения
    sql.Contains("WHERE") && sql.Contains("alice"), // в тексте есть условие и параметр
    sql.Replace("\n", " "));                       // печатаем SQL одной строкой

Console.WriteLine($"\nвсего проверок: {total}, расхождений: {fail}"); // сводка по стенду
Environment.ExitCode = fail == 0 ? 0 : 1;                              // код возврата: 0 — всё сошлось

// ---------- часть 1: свой посредник на чистом C# ----------

public interface IQueryHandler<in TQuery, out TResponse> // контракт обработчика запроса
{
    TResponse Handle(TQuery query);                       // единственный метод: запрос → ответ
}

public sealed class HandlerRegistry                       // словарь «тип запроса → вызов обработчика»
{
    private readonly Dictionary<Type, Func<object, object>> handlers = new(); // сам словарь
    public HandlerRegistry(IEnumerable<object> instances) // обработчики передаются объектами
    {
        foreach (var instance in instances)                // перебираем переданные обработчики
        {
            var contracts = instance.GetType().GetInterfaces() // все интерфейсы типа
                .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IQueryHandler<,>)); // только IQueryHandler<,>
            foreach (var contract in contracts)            // обычно он один
            {
                var queryType = contract.GetGenericArguments()[0]; // тип запроса — ключ словаря
                var handle = contract.GetMethod("Handle")!; // метод Handle этого контракта
                handlers[queryType] = request => handle.Invoke(instance, [request])!; // вызов через рефлексию
            }
        }
    }
    public object? Send(object request)                    // отправка запроса посреднику
    {
        if (!handlers.TryGetValue(request.GetType(), out var handler)) // ищем строго по типу запроса
            throw new HandlerNotFoundException(request.GetType()); // понятная ошибка вместо NullReference
        return handler(request);                           // вызываем найденный обработчик
    }
}

public sealed class HandlerNotFoundException(Type queryType) // своё исключение для «нет обработчика»
    : Exception($"Нет обработчика для запроса {queryType.Name}") // текст называют в тестах
{
}

public sealed class Pipeline                              // поведения вокруг обработчика
{
    private readonly List<Func<object, Func<object, object?>, object?>> steps = new(); // цепочка поведений
    private readonly List<string> trace;                  // журнал вызовов
    public Pipeline(List<string> trace) => this.trace = trace; // журнал передаём снаружи
    public Pipeline Use(Func<object, Func<object, object?>, object?> step) // добавить поведение
    {
        steps.Add(step);                                  // порядок добавления = снаружи внутрь
        return this;                                      // fluent-стиль
    }
    public object? Send(HandlerRegistry registry, object request) // отправка через цепочку
    {
        Func<object, object?> next = registry.Send;       // последнее звено — сам обработчик
        for (var i = steps.Count - 1; i >= 0; i--)         // собираем цепочку с конца
        {
            var step = steps[i];                          // текущее поведение
            var inner = next;                             // следующее звено фиксируем в замыкании
            next = forwarded => step(forwarded, inner);   // оборачиваем: поведение → следующее звено
        }
        return next(request);                             // запускаем самое внешнее звено
    }
}

public sealed record Double(int Value);                   // запрос «удвой число»
public sealed record Withdraw(decimal Amount);            // запрос «спиши сумму»
public sealed record Unknown;                             // запрос без обработчика

public sealed class DoubleHandler(List<string> trace)     // обработчик запроса Double
    : IQueryHandler<Double, int>                          // контракт: Double → int
{
    public int Handle(Double query)                       // чистая логика без зависимостей
    {
        trace.Add("handler");                             // отмечаем вызов в журнале
        return query.Value * 2;                           // удваиваем значение
    }
}

public sealed class WithdrawHandler(List<string> trace)   // обработчик запроса Withdraw
    : IQueryHandler<Withdraw, decimal>                    // контракт: Withdraw → decimal
{
    public decimal Handle(Withdraw query)                 // в стенде логики нет, важен факт вызова
    {
        trace.Add("handler");                             // отмечаем вызов в журнале
        return query.Amount;                              // возвращаем сумму как есть
    }
}


public sealed record OrderPlaced(string Id);              // уведомление «заказ оформлен»

public interface INotificationSubscriber<in T> where T : class // контракт подписчика на событие
{
    void Handle(T notification);                          // у уведомления нет ответа
}

public sealed class NotificationBus(IEnumerable<object> subscribers) // простейший веер событий
{
    public int Publish<T>(T notification) where T : class // возвращает число доставок
    {
        var delivered = 0;                                // счётчик доставок
        foreach (var subscriber in subscribers.OfType<INotificationSubscriber<T>>()) // все, кто умеет T
        {
            subscriber.Handle(notification);              // доставка подписчику
            delivered++;                                  // считаем доставку
        }
        return delivered;                                 // вызывающий видит, сколько подписчиков сработало
    }
}

public sealed class EmailSubscriber : INotificationSubscriber<OrderPlaced> // первый подписчик
{
    public void Handle(OrderPlaced notification) { }      // в стенде важен только факт вызова
}

public sealed class SmsSubscriber : INotificationSubscriber<OrderPlaced> // второй подписчик
{
    public void Handle(OrderPlaced notification) { }      // в стенде важен только факт вызова
}

public sealed class AuditSubscriber : INotificationSubscriber<OrderPlaced> // третий подписчик
{
    public void Handle(OrderPlaced notification) { }      // в стенде важен только факт вызова
}

// ---------- часть 2: то же самое на MediatR ----------

public static class MediatRTrace                          // журнал вызовов для MediatR-части
{
    public static readonly List<string> Items = new();    // общий список: поведения и обработчики
}

public static class NotificationTrace                     // журнал вызовов обработчиков уведомлений
{
    public static readonly List<string> Items = new();    // общий список
}

public sealed record CreateOrder(string Customer, decimal Total) : IRequest<Guid>; // команда: создать заказ

public sealed class CreateOrderHandler(ShopDb db)         // обработчик команды
    : IRequestHandler<CreateOrder, Guid>                  // контракт MediatR: запрос → ответ
{
    public async Task<Guid> Handle(CreateOrder request, CancellationToken cancellationToken) // вызывается посредником
    {
        MediatRTrace.Items.Add("handler");                // отмечаем вызов обработчика
        var order = new Order { Id = Guid.NewGuid(), Customer = request.Customer, Total = request.Total }; // новая сущность
        db.Orders.Add(order);                             // ставим в очередь на вставку
        await db.SaveChangesAsync(cancellationToken);      // запись в SQLite
        return order.Id;                                  // возвращаем идентификатор
    }
}

public sealed record FailCommand : IRequest<int>;         // команда, обработчик которой падает

public sealed class FailCommandHandler : IRequestHandler<FailCommand, int> // обработчик-«падение»
{
    public Task<int> Handle(FailCommand request, CancellationToken cancellationToken) // вызывается посредником
        => throw new ArgumentException("boom");           // исключение должно дойти до вызывающего
}

public sealed class AuditBehavior<TRequest, TResponse>    // поведение «аудит» — обёртка вокруг обработчика
    : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken) // стандартная сигнатура
    {
        MediatRTrace.Items.Add("audit:in");               // вход в поведение
        var response = await next();                      // вызов следующего звена цепочки
        MediatRTrace.Items.Add("audit:out");              // выход из поведения
        return response;                                  // ответ не меняем
    }
}

public sealed class ValidateBehavior<TRequest, TResponse> // поведение «валидация»
    : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken) // стандартная сигнатура
    {
        MediatRTrace.Items.Add("validate");               // отмечаем проверку
        if (request is CreateOrder { Total: <= 0m } invalid) // правило: сумма должна быть положительной
            throw new MediatRValidationException($"Total must be positive, got {invalid.Total}"); // останавливаем цепочку
        return await next();                              // правило прошло — идём дальше
    }
}

public sealed class MediatRValidationException(string message) : Exception(message) // своё исключение валидации
{
}


public sealed class CreateOrderFallback                   // перехватчик исключения для команды CreateOrder
    : IRequestExceptionHandler<CreateOrder, Guid, MediatRValidationException> // запрос / ответ / тип исключения
{
    public Task Handle(CreateOrder request, MediatRValidationException exception, // что пришло в перехватчик
        RequestExceptionHandlerState<Guid> state, CancellationToken cancellationToken) // состояние ответа и отмена
    {
        state.SetHandled(Guid.Empty);                     // помечаем исключение обработанным
        return Task.CompletedTask;                        // асинхронной работы нет
    }
}

public sealed record OrderShipped(Guid OrderId) : INotification; // событие «заказ отправлен»

public sealed class EmailOnShipped : INotificationHandler<OrderShipped> // первый обработчик события
{
    public Task Handle(OrderShipped notification, CancellationToken cancellationToken) // вызывается Publish
    {
        NotificationTrace.Items.Add("email");             // отмечаем вызов
        return Task.CompletedTask;                        // асинхронной работы нет
    }
}

public sealed class SmsOnShipped : INotificationHandler<OrderShipped> // второй обработчик события
{
    public Task Handle(OrderShipped notification, CancellationToken cancellationToken) // вызывается Publish
    {
        NotificationTrace.Items.Add("sms");               // отмечаем вызов
        return Task.CompletedTask;                        // асинхронной работы нет
    }
}

public sealed record SlowNotification : INotification;    // событие для замера параллельности

public sealed class SlowA : INotificationHandler<SlowNotification> // первый «медленный» обработчик
{
    public async Task Handle(SlowNotification notification, CancellationToken cancellationToken) // вызывается Publish
    {
        await Task.Delay(100, cancellationToken);         // имитация внешнего вызова на 100 мс
        NotificationTrace.Items.Add("slow-a");            // отмечаем завершение
    }
}

public sealed class SlowB : INotificationHandler<SlowNotification> // второй «медленный» обработчик
{
    public async Task Handle(SlowNotification notification, CancellationToken cancellationToken) // вызывается Publish
    {
        await Task.Delay(100, cancellationToken);         // имитация внешнего вызова на 100 мс
        NotificationTrace.Items.Add("slow-b");            // отмечаем завершение
    }
}

public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options) // контекст стороны записи
{
    public DbSet<Order> Orders => Set<Order>();           // таблица заказов
}

public sealed class Order                                 // сущность стороны записи
{
    public Guid Id { get; set; }                          // первичный ключ
    public string Customer { get; set; } = "";            // покупатель
    public decimal Total { get; set; }                    // сумма заказа
}

public sealed class OrderRow                              // модель чтения для Dapper
{
    public string Customer { get; set; } = "";            // покупатель: колонка TEXT
    public decimal Total { get; set; }                    // сумма заказа: SQLite хранит decimal как TEXT
}

