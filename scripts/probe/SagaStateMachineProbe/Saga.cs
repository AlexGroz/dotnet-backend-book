using MassTransit;                                                    // StateMachine, IConsumer и события
using MassTransit.EntityFrameworkCoreIntegration;                     // SagaDbContext, SagaClassMap, ISagaClassMap
using Microsoft.EntityFrameworkCore;                                  // DbContext и DbSet
using Microsoft.EntityFrameworkCore.Metadata.Builders;                // EntityTypeBuilder в карте состояния

namespace SagaDemo;

// Типы саги вынесены в отдельный файл: сообщения, состояние, автомат и консьюмеры.


// ── Сообщения: команды к сервисам и события от них ───────────────────────────────────
record OrderPlaced(Guid OrderId, string Sku, decimal Amount);         // внешний старт: заказ оформлен
record TakePayment(Guid OrderId, decimal Amount);                     // команда «списать деньги»
record PaymentTaken(Guid OrderId);                                     // событие: деньги списаны
record RefundPayment(Guid OrderId);                                    // команда «вернуть деньги»
record PaymentRefunded(Guid OrderId);                                  // событие: возврат прошёл
record ReserveStock(Guid OrderId, string Sku);                         // команда «зарезервировать товар»
record StockReserved(Guid OrderId);                                    // событие: резерв есть
record StockNotReserved(Guid OrderId, string Reason);                  // событие: склад отказал
record ShipOrder(Guid OrderId);                                        // команда «отгрузить»
record OrderShipped(Guid OrderId);                                     // событие: отгружено
record OrderCompleted(Guid OrderId);                                   // финал успешного процесса
record OrderCancelled(Guid OrderId);                                   // финал после компенсации

static class Journal                                                  // журнал сообщений: один на процесс
{
    static readonly object Gate = new();                               // замок: пишут консьюмеры, читает main
    static readonly List<string> Items = new();                        // строки в порядке появления

    public static void Add(string message)                             // добавить запись в журнал
    {
        lock (Gate) Items.Add(message);                                // под замком, чтобы не потерять строку
    }

    public static string Chain()                                       // вся цепочка строкой, как её увидит проверка
    {
        lock (Gate) return string.Join(", ", Items);                   // одна строка для сравнения
    }

    public static string[] Snapshot()                                  // копия журнала на текущий момент
    {
        lock (Gate) return Items.ToArray();                            // копия под замком
    }

    public static void Clear()                                         // очистить перед новым сценарием
    {
        lock (Gate) Items.Clear();                                     // под замком
    }
}

static class StockDb                                                  // «склад»: что есть в наличии
{
    public static readonly Dictionary<string, bool> Available = new();  // артикул → есть ли товар
}

// ── Состояние саги: строка в таблице, ключ — идентификатор заказа ─────────────────────
class OrderState : SagaStateMachineInstance, ISagaVersion              // интерфейсы MassTransit
{
    public Guid CorrelationId { get; set; }                            // ключ саги = OrderId
    public string CurrentState { get; set; } = null!;                  // текущее состояние автомата
    public int Version { get; set; }                                   // версия строки: оптимистичная блокировка
    public string Sku { get; set; } = null!;                           // что заказывали
    public decimal Amount { get; set; }                                // сколько списали
}

class OrderSagaDbContext : SagaDbContext                              // контекст EF для состояния саги
{
    public OrderSagaDbContext(DbContextOptions<OrderSagaDbContext> options) : base(options) { } // опции из DI
    public DbSet<OrderState> Sagas => Set<OrderState>();               // таблица саг
    protected override IEnumerable<ISagaClassMap> Configurations        // как мапить состояние в таблицу
    {
        get { yield return new OrderStateMap(); }                      // одна карта — наше состояние
    }
}

class OrderStateMap : SagaClassMap<OrderState>                        // карта состояния: колонки и длины
{
    protected override void Configure(EntityTypeBuilder<OrderState> entity, ModelBuilder model) // настройка колонок
    {
        entity.Property(x => x.CurrentState).HasMaxLength(64);         // состояние храним строкой
        entity.Property(x => x.Sku).HasMaxLength(64);                  // артикул
        entity.Property(x => x.Version).IsConcurrencyToken();          // версия участвует в UPDATE ... WHERE Version=?
    }
}

// ── Сага: конечный автомат с явными шагами и откатом ─────────────────────────────────
class OrderStateMachine : MassTransitStateMachine<OrderState>          // MassTransit: сага как конечный автомат
{
    public State Charging { get; private set; } = null!;               // шаг 1: списываем деньги
    public State Reserving { get; private set; } = null!;              // шаг 2: резервируем товар (pivot)
    public State Shipping { get; private set; } = null!;               // шаг 3: отгружаем
    public State Compensating { get; private set; } = null!;           // откат после сбоя
    public Event<OrderPlaced> OrderPlaced { get; private set; } = null!;            // старт процесса
    public Event<PaymentTaken> PaymentTaken { get; private set; } = null!;          // деньги списаны
    public Event<StockReserved> StockReserved { get; private set; } = null!;        // резерв есть
    public Event<StockNotReserved> StockNotReserved { get; private set; } = null!;  // склад отказал
    public Event<PaymentRefunded> PaymentRefunded { get; private set; } = null!;    // возврат прошёл
    public Event<OrderShipped> OrderShipped { get; private set; } = null!;          // отгружено

    public OrderStateMachine()                                         // здесь описан весь граф переходов
    {
        InstanceState(x => x.CurrentState);                            // где хранить текущее состояние
        Event(() => OrderPlaced, e => e.CorrelateById(m => m.Message.OrderId));     // сагу находим по OrderId
        Event(() => PaymentTaken, e => e.CorrelateById(m => m.Message.OrderId));    // и остальные события тоже
        Event(() => StockReserved, e => e.CorrelateById(m => m.Message.OrderId)); // резерв получен
        Event(() => StockNotReserved, e => e.CorrelateById(m => m.Message.OrderId)); // отказ склада
        Event(() => PaymentRefunded, e => e.CorrelateById(m => m.Message.OrderId)); // возврат прошёл
        Event(() => OrderShipped, e => e.CorrelateById(m => m.Message.OrderId)); // отгружено

        Initially(                                                     // что делает сага в самом начале
            When(OrderPlaced)                                          // пришёл новый заказ
                .Then(c =>                                             // запоминаем данные в состоянии саги
                {
                    c.Saga.Sku = c.Message.Sku;                        // что заказали
                    c.Saga.Amount = c.Message.Amount;                  // сколько платить
                })
                .TransitionTo(Charging)                                // состояние: списываем деньги
                .Publish(c => new TakePayment(c.Saga.CorrelationId, c.Saga.Amount))); // команда платежам

        During(Charging,                                               // пока деньги не списаны
            When(PaymentTaken)                                         // деньги списаны
                .TransitionTo(Reserving)                               // следующий шаг — склад
                .Publish(c => new ReserveStock(c.Saga.CorrelationId, c.Saga.Sku))); // команда складу

        During(Reserving,                                              // pivot: деньги уже списаны
            When(StockReserved)                                        // резерв получен
                .TransitionTo(Shipping)                                // идём вперёд, а не назад
                .Publish(c => new ShipOrder(c.Saga.CorrelationId)),    // команда отгрузке
            When(StockNotReserved)                                     // склад отказал после pivot
                .TransitionTo(Compensating)                            // назад уже нельзя — только компенсация
                .Publish(c => new RefundPayment(c.Saga.CorrelationId))); // вернуть деньги

        During(Shipping,                                               // отгрузка
            When(OrderShipped)                                         // отгружено
                .Publish(c => new OrderCompleted(c.Saga.CorrelationId)) // сообщить: заказ готов
                .Finalize());                                          // финальное состояние

        During(Compensating,                                           // откат
            When(PaymentRefunded)                                      // деньги вернулись
                .Publish(c => new OrderCancelled(c.Saga.CorrelationId)) // отменить заказ
                .Finalize());                                          // финальное состояние

        // SetCompletedWhenFinalized() намеренно не вызываем: он удаляет строку саги из базы,
        // а нам нужно видеть, чем закончился процесс (аудит и разбор инцидентов).
    }
}

// ── Сервисы: обычные консьюмеры, которые публикуют результат своей работы ────────────
class PaymentConsumer : IConsumer<TakePayment>, IConsumer<RefundPayment> // «сервис платежей»
{
    public Task Consume(ConsumeContext<TakePayment> context)           // списать деньги
    {
        Journal.Add("payment:taken");                                  // отметка в журнале
        return context.Publish(new PaymentTaken(context.Message.OrderId)); // сообщили результат
    }

    public Task Consume(ConsumeContext<RefundPayment> context)         // вернуть деньги
    {
        Journal.Add("payment:refunded");                               // отметка в журнале
        return context.Publish(new PaymentRefunded(context.Message.OrderId)); // сообщили результат
    }
}

class StockConsumer : IConsumer<ReserveStock>                         // «сервис склада»
{
    public Task Consume(ConsumeContext<ReserveStock> context)          // зарезервировать товар
    {
        if (StockDb.Available.TryGetValue(context.Message.Sku, out var ok) && ok) // товар есть на складе
        {
            Journal.Add("stock:reserved");                             // отметка в журнале
            return context.Publish(new StockReserved(context.Message.OrderId)); // резерв получен
        }
        Journal.Add("stock:rejected");                                 // отметка в журнале
        return context.Publish(new StockNotReserved(context.Message.OrderId, "нет на складе")); // отказ
    }
}

class ShippingConsumer : IConsumer<ShipOrder>                         // «сервис отгрузки»
{
    public Task Consume(ConsumeContext<ShipOrder> context)             // отгрузить заказ
    {
        Journal.Add("shipping:shipped");                               // отметка в журнале
        return context.Publish(new OrderShipped(context.Message.OrderId)); // сообщили результат
    }
}

class Observer : IConsumer<OrderCompleted>, IConsumer<OrderCancelled> // наблюдатель за финалом процесса
{
    public Task Consume(ConsumeContext<OrderCompleted> context)        // процесс закончился успешно
    {
        Journal.Add("final:completed");                                // отметка в журнале
        return Task.CompletedTask;                                     // больше ничего не делаем
    }

    public Task Consume(ConsumeContext<OrderCancelled> context)        // процесс закончился откатом
    {
        Journal.Add("final:cancelled");                                // отметка в журнале
        return Task.CompletedTask;                                     // больше ничего не делаем
    }
}




