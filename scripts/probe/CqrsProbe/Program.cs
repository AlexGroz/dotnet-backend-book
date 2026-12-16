// Стенд главы «Команда и Медиатор»: один сценарий «создать заказ со скидкой и прочитать сумму»
// сначала живёт в толстом сервисе, затем — в командах и запросах; свой мини-диспетчер показывает,
// из чего сделан медиатор, а MediatR 12.4.1 — как это выглядит в проде.
// Отдельно измеряется цена косвенности: аллокации, время и стек вызовов.
using System.Diagnostics;                               // Stopwatch: замер времени Send и прямого вызова
using MediatR;                                          // IRequest, IRequestHandler, ISender, IPublisher
using Microsoft.Extensions.DependencyInjection;         // ServiceCollection, AddMediatR, scope

var fail = 0;                                           // сколько проверок не сошлось
var total = 0;                                          // сколько проверок всего
void Check(string name, bool ok, string got)            // единый формат вывода любой проверки
{
    total++;                                            // ещё одна проверка
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} | {name} | {got}"); // печатаем результат строкой
    if (!ok) fail++;                                    // расхождение попадёт в код возврата
}

Console.WriteLine("== толстый сервис: один класс делает всё ==");

var store = new OrderStore();                           // хранилище в памяти
var service = new OrderService(store);                  // «толстый» сервис: создание, скидка, чтение
var serviceId = service.CreateOrder(1000m, withDiscount: true); // создать заказ со скидкой ×0.9
var serviceTotal = service.GetTotal(serviceId);         // прочитать сумму
Check("толстый сервис: создание со скидкой ×0.9 → 900",
    serviceTotal == 900m, $"id={serviceId}, total={serviceTotal}");

Console.WriteLine("== свой мини-диспетчер: команда — объект, медиатор — поиск обработчика ==");

var miniStore = new OrderStore();                       // отдельное хранилище для мини-диспетчера
var mini = new MiniDispatcher();                        // посредник на словаре: тип запроса → вызов
mini.Register<CreateMiniOrder, int>(c => miniStore.Create(Math.Round(c.Total * 0.9m, 2))); // команда меняет состояние
mini.Register<MiniTotal, decimal>(q => miniStore.Get(q.Id)); // запрос только читает
var miniId = mini.Send<int>(new CreateMiniOrder(1000m)); // команда: создаёт заказ со скидкой
var miniTotal = mini.Send<decimal>(new MiniTotal(miniId)); // запрос: читает сумму
Check("мини-диспетчер: тот же сценарий даёт 900 и одно состояние",
    miniTotal == 900m && miniStore.Count == 1, $"id={miniId}, total={miniTotal}, заказов={miniStore.Count}");
var miniAfterQuery = miniStore.Count;                   // сколько заказов после запроса
mini.Send<decimal>(new MiniTotal(miniId));              // ещё один запрос
Check("мини-диспетчер: запрос состояние не меняет",
    miniStore.Count == miniAfterQuery, $"заказов до={miniAfterQuery}, после={miniStore.Count}");
var miniError = "исключения не было";                   // чем кончится запрос без обработчика
try { mini.Send<int>(new UnknownMini()); }              // в словаре нет такого типа
catch (Exception ex) { miniError = ex.GetType().Name; }  // ловим и печатаем тип
Check("мини-диспетчер: неизвестный запрос падает, а не возвращает null",
    miniError == "KeyNotFoundException", $"исключение: {miniError}");

Console.WriteLine("== MediatR 12.4.1: IRequest<T> + IRequestHandler<,> ==");

var services = new ServiceCollection();                 // контейнер Microsoft
services.AddSingleton<OrderStore>();                    // хранилище — singleton
services.AddSingleton<NotificationLog>();               // журнал уведомлений — singleton
services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(MiniDispatcher).Assembly)); // скан хендлеров сборки
using var provider = services.BuildServiceProvider();   // собираем контейнер
using var scope = provider.CreateScope();               // хендлеры живут в scope
var sender = scope.ServiceProvider.GetRequiredService<ISender>();     // контракт «отправить запрос»
var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>(); // контракт «опубликовать событие»
var mStore = scope.ServiceProvider.GetRequiredService<OrderStore>(); // хранилище из контейнера
var log = scope.ServiceProvider.GetRequiredService<NotificationLog>(); // журнал из контейнера

var mId = await sender.Send(new CreateOrderCommand(1000m), CancellationToken.None); // команда через медиатор
Check("MediatR Send команды: заказ создан, id получен",
    mStore.Count == 1 && mId > 0, $"id={mId}, заказов={mStore.Count}");
var mTotal = await sender.Send(new GetTotalQuery(mId), CancellationToken.None); // запрос через медиатор
Check("MediatR Send запроса: возвращает сумму 900",
    mTotal == 900m, $"total={mTotal}");
var countBefore = mStore.Count;                         // сколько заказов до запроса
await sender.Send(new GetTotalQuery(mId), CancellationToken.None); // ещё один запрос
Check("MediatR: запрос состояние не меняет",
    mStore.Count == countBefore, $"заказов до={countBefore}, после={mStore.Count}");
Check("MediatR Publish: событие дошло до обоих подписчиков",
    string.Join(", ", log.Lines) == $"email:{mId}, audit:{mId}", string.Join(", ", log.Lines));
Check("ISender и IPublisher — независимые интерфейсы",
    typeof(ISender) != typeof(IPublisher)
    && !typeof(IPublisher).IsAssignableFrom(typeof(ISender))
    && !typeof(ISender).IsAssignableFrom(typeof(IPublisher)),
    $"{nameof(ISender)} и {nameof(IPublisher)} не наследуют друг друга");
var mediator = scope.ServiceProvider.GetRequiredService<IMediator>(); // IMediator — оба контракта сразу
Check("IMediator реализует и ISender, и IPublisher",
    mediator is ISender && mediator is IPublisher, $"тип: {mediator.GetType().Name}");
var ping1 = scope.ServiceProvider.GetRequiredService<IRequestHandler<PingCommand, int>>(); // первый resolve
var ping2 = scope.ServiceProvider.GetRequiredService<IRequestHandler<PingCommand, int>>(); // второй resolve
Check("MediatR: обработчики зарегистрированы transient",
    !ReferenceEquals(ping1, ping2), $"тот же экземпляр: {ReferenceEquals(ping1, ping2)}");
var unknownError = "исключения не было";                 // чем кончится запрос без обработчика
try { await sender.Send(new UnknownRequest(), CancellationToken.None); } // тип запроса без пары
catch (Exception ex) { unknownError = $"{ex.GetType().Name}: {ex.Message.Split('\n')[0]}"; } // тип и первая строка
Check("MediatR: неизвестный запрос — понятное исключение",
    unknownError.Contains("UnknownRequest"), unknownError);

Console.WriteLine("== цена косвенности: аллокации, время и стек ==");

var pingHandler = scope.ServiceProvider.GetRequiredService<IRequestHandler<PingCommand, int>>(); // прямой вызов
var ping = new PingCommand();                           // команда-пустышка: возвращает 42
const int N = 200_000;                                  // сколько вызовов в замере
var sinkInt = new int[1];                               // сюда кладём результат, чтобы JIT не выбросил вызов
var directAlloc = AllocPerDirect(N, pingHandler, ping); // аллокации прямого Handle
var sendAlloc = AllocPerSend(N, sender, ping);          // аллокации через ISender.Send
Check("аллокации: прямой вызов обработчика",            // базовая линия
    directAlloc >= 0, $"прямой {directAlloc} Б, Send {sendAlloc} Б на вызов");
Check("аллокации: Send не дешевле прямого вызова",      // медиатор добавляет работу
    sendAlloc >= directAlloc, $"Send {sendAlloc} Б против прямого {directAlloc} Б");
var directMs = MsPerDirect(N, pingHandler, ping);       // время прямых вызовов
var sendMs = MsPerSend(N, sender, ping);                // время через Send
Check("время: Send медленнее прямого вызова",            // медиатор ищет обработчик на каждом вызове
    sendMs >= directMs && sendMs <= directMs * 50 + 100, // порог верхний грубый: таймер шумный
    $"прямой {directMs:0.0} мс, Send {sendMs:0.0} мс на {N} вызовов");
var throwHandler = scope.ServiceProvider.GetRequiredService<IRequestHandler<ThrowCommand, int>>(); // падающий хендлер
var directTrace = StackOf(null, throwHandler);          // стек прямого вызова
var sendTrace = StackOf(sender, throwHandler);          // стек через Send
Check("стек: при Send в трассировке появляются кадры MediatR",
    sendTrace.Contains("MediatR") && !directTrace.Contains("MediatR"),
    $"кадров: Send {sendTrace.Split('\n').Length}, прямой {directTrace.Split('\n').Length}");
Check("стек: через медиатор кадров больше",
    sendTrace.Split('\n').Length > directTrace.Split('\n').Length,
    $"Send {sendTrace.Split('\n').Length} против прямого {directTrace.Split('\n').Length}");

Console.WriteLine($"\nитог: {total - fail} из {total} проверок сошлись"); // сводка прогона
return fail == 0 ? 0 : 1;                               // ненулевой код возврата при расхождении

long AllocPerDirect(int n, IRequestHandler<PingCommand, int> handler, PingCommand command) // аллокации прямого Handle
{
    sinkInt[0] = handler.Handle(command, default).GetAwaiter().GetResult(); // прогрев: JIT
    var before = GC.GetAllocatedBytesForCurrentThread(); // байты до замера
    for (var i = 0; i < n; i++) sinkInt[0] = handler.Handle(command, default).GetAwaiter().GetResult(); // n вызовов
    return (GC.GetAllocatedBytesForCurrentThread() - before) / n; // байт на вызов
}

long AllocPerSend(int n, ISender s, PingCommand command) // аллокации Send
{
    sinkInt[0] = s.Send(command).GetAwaiter().GetResult(); // прогрев
    var before = GC.GetAllocatedBytesForCurrentThread(); // байты до замера
    for (var i = 0; i < n; i++) sinkInt[0] = s.Send(command).GetAwaiter().GetResult(); // n вызовов
    return (GC.GetAllocatedBytesForCurrentThread() - before) / n; // байт на вызов
}

double MsPerDirect(int n, IRequestHandler<PingCommand, int> handler, PingCommand command) // время прямых вызовов
{
    for (var i = 0; i < 1000; i++) sinkInt[0] = handler.Handle(command, default).GetAwaiter().GetResult(); // прогрев
    var sw = Stopwatch.StartNew();                       // включаем таймер
    for (var i = 0; i < n; i++) sinkInt[0] = handler.Handle(command, default).GetAwaiter().GetResult(); // n вызовов
    sw.Stop();                                           // останавливаем таймер
    return sw.Elapsed.TotalMilliseconds;                 // миллисекунды на n вызовов
}

double MsPerSend(int n, ISender s, PingCommand command)  // время через Send
{
    for (var i = 0; i < 1000; i++) sinkInt[0] = s.Send(command).GetAwaiter().GetResult(); // прогрев
    var sw = Stopwatch.StartNew();                       // включаем таймер
    for (var i = 0; i < n; i++) sinkInt[0] = s.Send(command).GetAwaiter().GetResult(); // n вызовов
    sw.Stop();                                           // останавливаем таймер
    return sw.Elapsed.TotalMilliseconds;                 // миллисекунды на n вызовов
}

string StackOf(ISender? s, IRequestHandler<ThrowCommand, int> handler) // стек при исключении из обработчика
{
    try
    {
        if (s is null) handler.Handle(new ThrowCommand(), default).GetAwaiter().GetResult(); // прямой вызов
        else s.Send(new ThrowCommand()).GetAwaiter().GetResult(); // вызов через медиатор
    }
    catch (InvalidOperationException ex)                 // ожидаемое «boom» из обработчика
    {
        return ex.StackTrace ?? "";                      // текст стека вызовов
    }
    return "";                                           // исключения не было — пустой стек
}

public sealed class OrderStore                               // хранилище заказов в памяти
{
    private readonly Dictionary<int, decimal> _totals = new(); // id → сумма
    private int _next = 1;                                   // следующий id
    public int Count => _totals.Count;                       // сколько заказов
    public int Create(decimal total)                         // создать заказ, вернуть id
    {
        var id = _next++;                                    // выдаём следующий id
        _totals[id] = total;                                 // сохраняем сумму
        return id;                                           // возвращаем id
    }
    public decimal Get(int id) => _totals[id];               // прочитать сумму по id
    public void Apply(int id, decimal multiplier)            // применить скидку (множитель)
        => _totals[id] = Math.Round(_totals[id] * multiplier, 2); // округляем до копеек
}

public sealed class OrderService                            // «толстый» сервис: всё в одном классе
{
    private readonly OrderStore _store;                      // хранилище
    public OrderService(OrderStore store) => _store = store; // зависимость снаружи
    public int CreateOrder(decimal total, bool withDiscount) // создание заказа
    {
        if (total <= 0) throw new ArgumentOutOfRangeException(nameof(total)); // проверка
        var id = _store.Create(total);                       // сохранили
        if (withDiscount) _store.Apply(id, 0.9m);            // скидка ×0.9, если просили
        return id;                                           // вернули id
    }
    public void ApplyDiscount(int id) => _store.Apply(id, 0.9m); // скидка отдельным методом
    public decimal GetTotal(int id) => _store.Get(id);       // чтение суммы
}

public sealed record CreateMiniOrder(decimal Total);         // команда: создать заказ со скидкой
public sealed record MiniTotal(int Id);                      // запрос: прочитать сумму
public sealed record UnknownMini;                            // запрос без обработчика

public sealed class MiniDispatcher                          // посредник на словаре: тип запроса → вызов
{
    private readonly Dictionary<Type, Func<object, object?>> _map = new(); // таблица обработчиков
    public void Register<TRequest, TResponse>(Func<TRequest, TResponse> handler) where TRequest : notnull // регистрация
        => _map[typeof(TRequest)] = r => handler((TRequest)r); // ключ — тип запроса
    public TResponse Send<TResponse>(object request)         // найти обработчик и вызвать
        => (TResponse)_map[request.GetType()](request)!;     // неизвестный тип — KeyNotFoundException
}

public sealed record CreateOrderCommand(decimal Total) : IRequest<int>;  // команда: меняет состояние, возвращает id
public sealed record GetTotalQuery(int OrderId) : IRequest<decimal>;     // запрос: читает и ничего не меняет
public sealed record PingCommand : IRequest<int>;                        // команда-пустышка для замеров
public sealed record ThrowCommand : IRequest<int>;                       // команда, которая бросает исключение
public sealed record UnknownRequest : IRequest<int>;                     // запрос без обработчика
public sealed record OrderCreated(int OrderId, decimal Total) : INotification; // событие после команды

public sealed class NotificationLog                          // журнал уведомлений
{
    public List<string> Lines { get; } = new();              // что и в каком порядке пришло
}

public sealed class CreateOrderHandler : IRequestHandler<CreateOrderCommand, int> // обработчик команды
{
    private readonly OrderStore _store;                      // хранилище
    private readonly IPublisher _publisher;                  // публикация события
    public CreateOrderHandler(OrderStore store, IPublisher publisher) // оба приходят из контейнера
    {
        _store = store;                                      // запоминаем хранилище
        _publisher = publisher;                              // запоминаем публикатор
    }
    public async Task<int> Handle(CreateOrderCommand request, CancellationToken ct) // обработка команды
    {
        var total = Math.Round(request.Total * 0.9m, 2);     // скидка ×0.9 — правило команды
        var id = _store.Create(total);                       // изменили состояние
        await _publisher.Publish(new OrderCreated(id, total), ct); // уведомили подписчиков
        return id;                                           // вернули id
    }
}

public sealed class GetTotalHandler : IRequestHandler<GetTotalQuery, decimal> // обработчик запроса
{
    private readonly OrderStore _store;                      // хранилище
    public GetTotalHandler(OrderStore store) => _store = store; // DI
    public Task<decimal> Handle(GetTotalQuery request, CancellationToken ct) // только чтение
        => Task.FromResult(_store.Get(request.OrderId));     // состояние не меняется
}

public sealed class PingHandler : IRequestHandler<PingCommand, int>          // пустышка для замеров
{
    public Task<int> Handle(PingCommand request, CancellationToken ct) => Task.FromResult(42); // 42
}

public sealed class ThrowHandler : IRequestHandler<ThrowCommand, int>        // бросает для замера стека
{
    public Task<int> Handle(ThrowCommand request, CancellationToken ct) => throw new InvalidOperationException("boom"); // падение
}

public sealed class EmailOnOrderCreated : INotificationHandler<OrderCreated> // подписчик №1
{
    private readonly NotificationLog _log;                   // журнал
    public EmailOnOrderCreated(NotificationLog log) => _log = log; // DI
    public Task Handle(OrderCreated n, CancellationToken ct) // обработка события
    {
        _log.Lines.Add($"email:{n.OrderId}");                // «письмо» клиенту
        return Task.CompletedTask;                           // синхронно завершено
    }
}

public sealed class AuditOnOrderCreated : INotificationHandler<OrderCreated> // подписчик №2
{
    private readonly NotificationLog _log;                   // журнал
    public AuditOnOrderCreated(NotificationLog log) => _log = log; // DI
    public Task Handle(OrderCreated n, CancellationToken ct) // обработка события
    {
        _log.Lines.Add($"audit:{n.OrderId}");                // «запись в аудит»
        return Task.CompletedTask;                           // синхронно завершено
    }
}

