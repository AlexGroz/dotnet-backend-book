// Стенд главы 11 «DDD: предметная область, агрегаты и инварианты».
//
// Проверяется только то, что видно в коде и в прогоне: структурное равенство
// value object против ссылочного у класса, работа инвариантов агрегата,
// коллекция «только на чтение» и события, которые забираются один раз.
// Общий язык (ubiquitous language) и границы контекста прогоном не проверяются —
// это договорённости команды, и в главе они разобраны словами.

// Счётчик расхождений: в конце процесс завершится кодом 1, если что-то не сошлось
var failures = 0;

// Счётчик выполненных проверок: печатается в итоге, чтобы число в главе бралось из прогона
var checks = 0;

// Печать одной проверки: имя, совпало ли ожидание, что получилось
void Check(string name, bool ok, string details)
{
    Console.WriteLine((ok ? "ok    " : "ПРОВАЛ") + " | " + name + " | " + details);   // строка результата
    checks++;                                                                         // считаем выполненные проверки
    if (!ok) failures++;                                                              // расхождение копится в счётчик
}

// ---------- 1. Value object: record даёт структурное равенство ----------
Console.WriteLine("== 1. Value object на record против обычного класса ==");
var moneyA = new Money(100m, "EUR");                                                 // первый экземпляр
var moneyB = new Money(100m, "EUR");                                                 // второй, с теми же значениями
Check("два record с одинаковыми полями равны",                                        // record сравнивает значения, а не ссылки
    moneyA == moneyB,                                                               // оператор == у record структурный
    $"moneyA == moneyB: {moneyA == moneyB}");                                        // печатаем результат
Check("но это разные объекты в памяти",                                               // равенство значений не делает их одним объектом
    !ReferenceEquals(moneyA, moneyB),                                                // ссылки разные
    "ReferenceEquals = " + ReferenceEquals(moneyA, moneyB));                         // печатаем false
Check("хеш-коды совпадают",                                                          // следствие: record годится в ключи словаря
    moneyA.GetHashCode() == moneyB.GetHashCode(),                                    // хеш считается по полям
    "хеши: " + moneyA.GetHashCode() + " и " + moneyB.GetHashCode());                 // печатаем оба
var classA = new MoneyAsClass(100m, "EUR");                                          // обычный класс с теми же полями
var classB = new MoneyAsClass(100m, "EUR");                                          // второй экземпляр
Check("у класса с теми же полями равенства нет",                                      // по умолчанию класс сравнивает ссылки
    !classA.Equals(classB),                                                          // Equals вернёт false
    "Equals = " + classA.Equals(classB));                                            // печатаем результат

// ---------- 2. Value object сам проверяет свои правила ----------
Console.WriteLine("== 2. Правила внутри value object ==");
var sum = moneyA.Add(new Money(50m, "EUR"));                                         // складываем одинаковые валюты
Check("сложение одной валюты работает",                                               // 100 + 50 = 150 EUR
    sum.Amount == 150m && sum.Currency == "EUR",                                    // сверяем сумму и валюту
    sum.ToString());                                                                 // печатаем результат
Exception? currencyEx = null;                                                        // сюда попадёт исключение
try
{
    moneyA.Add(new Money(50m, "USD"));                                               // разные валюты складывать нельзя
}
catch (Exception ex)
{
    currencyEx = ex;                                                                 // ловим запрет
}
Check("сложение разных валют бросает исключение",                                     // правило живёт в типе, а не в сервисе
    currencyEx is InvalidOperationException,                                          // ожидаем InvalidOperationException
    currencyEx?.GetType().Name ?? "исключения не было");                              // что получилось
Exception? negativeEx = null;                                                        // сюда попадёт исключение
try
{
    _ = new Money(-1m, "EUR");                                                       // отрицательная сумма невозможна
}
catch (Exception ex)
{
    negativeEx = ex;                                                                 // ловим запрет в конструкторе
}
Check("отрицательная сумма отвергается в конструкторе",                               // проверка в конструкторе, а не в вызывающем коде
    negativeEx is ArgumentOutOfRangeException,                                       // ожидаем ArgumentOutOfRangeException
    negativeEx?.GetType().Name ?? "исключения не было");                              // что получилось

// ---------- 3. Агрегат держит инварианты ----------
Console.WriteLine("== 3. Инварианты агрегата ==");
var order = new Order();                                                             // новый заказ: позиций нет
for (var i = 0; i < 10; i++)                                                         // добавляем ровно десять позиций
{
    order.AddLine("SKU-" + i, 1, new Money(10m, "EUR"));                             // каждая по 10 EUR
}
Check("десять позиций добавлены",                                                     // лимит ещё не превышен
    order.Lines.Count == 10,                                                         // считаем позиции
    "позиций: " + order.Lines.Count);                                                // печатаем число
Exception? limitEx = null;                                                           // сюда попадёт исключение
try
{
    order.AddLine("SKU-10", 1, new Money(10m, "EUR"));                                // одиннадцатая позиция — сверх лимита
}
catch (Exception ex)
{
    limitEx = ex;                                                                    // ловим отказ
}
Check("одиннадцатая позиция отвергнута",                                              // инвариант «не больше 10 позиций»
    limitEx is InvalidOperationException,                                            // ожидаем InvalidOperationException
    limitEx?.GetType().Name ?? "исключения не было");                                 // что получилось
Check("после отказа состояние не изменилось",                                          // главное свойство инварианта: откат
    order.Lines.Count == 10,                                                          // позиций по-прежнему десять
    "позиций: " + order.Lines.Count);                                                 // печатаем число
Exception? qtyEx = null;                                                             // сюда попадёт исключение
try
{
    order.AddLine("SKU-X", 0, new Money(10m, "EUR"));                                // количество 0 бессмысленно
}
catch (Exception ex)
{
    qtyEx = ex;                                                                      // ловим отказ
}
Check("нулевое количество отвергнуто",                                                // второе правило агрегата
    qtyEx is ArgumentOutOfRangeException,                                            // ожидаем ArgumentOutOfRangeException
    qtyEx?.GetType().Name ?? "исключения не было");                                   // что получилось


// ---------- 4. Переход состояния, который нельзя повторить ----------
Console.WriteLine("== 4. Оплата заказа ==");
var total = order.Total();                                                           // агрегат сам считает итог
order.Pay(total);                                                                    // первая оплата проходит
Check("заказ оплачен",                                                               // состояние изменилось
    order.IsPaid,                                                                   // флаг оплаты выставлен
    "IsPaid = " + order.IsPaid);                                                     // печатаем состояние
Exception? payTwiceEx = null;                                                        // сюда попадёт исключение
try
{
    order.Pay(total);                                                                // вторая оплата того же заказа
}
catch (Exception ex)
{
    payTwiceEx = ex;                                                                 // ловим запрет
}
Check("повторная оплата отвергнута",                                                  // идемпотентность на уровне домена
    payTwiceEx is InvalidOperationException,                                          // ожидаем InvalidOperationException
    payTwiceEx?.GetType().Name ?? "исключения не было");                              // что получилось

// ---------- 5. Наружу — только чтение ----------
Console.WriteLine("== 5. Коллекция позиций только на чтение ==");
var linesType = typeof(Order).GetProperty("Lines")!.PropertyType;                    // тип свойства Lines
Check("свойство Lines объявлено как IReadOnlyCollection",                              // наружу не отдаётся List<T>
    linesType.IsGenericType && linesType.GetGenericTypeDefinition() == typeof(IReadOnlyCollection<>),   // сверяем тип
    linesType.Name);                                                                 // печатаем имя типа
var linesMembers = typeof(IReadOnlyCollection<OrderLine>).GetMethods()               // что обещает интерфейс
    .Select(m => m.Name).ToHashSet();                                                // только имена методов
Check("в IReadOnlyCollection нет Add",                                               // метода записи нет вовсе
    !linesMembers.Contains("Add"),                                                   // проверяем отсутствие
    "имён методов: " + linesMembers.Count);                                          // сколько всего имён
Check("внутри агрегата позиции всё-таки List",                                        // приватное поле — обычный список
    order.GetLinesFieldType() == typeof(List<OrderLine>),                            // проверяем через отдельный метод
    order.GetLinesFieldType().Name);                                                 // печатаем имя типа

// ---------- 6. Доменные события собираются и забираются один раз ----------
Console.WriteLine("== 6. Доменные события агрегата ==");
var firstPull = order.PullEvents();                                                   // забираем накопленные события
Check("событие оплаты накопилось",                                                    // в агрегате есть что публиковать
    firstPull.Count == 1 && firstPull[0] is OrderPaid,                                // одно событие нужного типа
    "событий: " + firstPull.Count + ", тип: " + (firstPull.Count > 0 ? firstPull[0].GetType().Name : "—"));   // что именно
var secondPull = order.PullEvents();                                                   // второй вызов — сразу после первого
Check("повторный забор событий пуст",                                                  // события не публикуются дважды
    secondPull.Count == 0,                                                            // второй раз забирать нечего
    "событий: " + secondPull.Count);                                                  // печатаем число

// ---------- 7. Тип в подписи не защищает: IReadOnlyCollection приводится к IList ----------
Console.WriteLine("== 7. Обход инварианта через приведение ==");
var probeOrder = new Order();                                                         // отдельный заказ, чтобы не портить предыдущие проверки
probeOrder.AddLine("A", 1, new Money(10m, "EUR"));                                    // одна позиция через метод агрегата
var bypass = (IList<OrderLine>)probeOrder.Lines;                                      // приведение проходит: за интерфейсом лежит тот же List
bypass.Add(new OrderLine("B", 1, new Money(10m, "EUR")));                             // запись в обход AddLine
Check("через IList инвариант обходится",                                               // тип в подписи защищает только от случайной ошибки
    probeOrder.Lines.Count == 2,                                                      // позиция добавилась без проверок
    "позиций: " + probeOrder.Lines.Count);                                            // печатаем число


// Итог: код возврата 0 — все проверки сошлись, 1 — есть расхождения
Console.WriteLine();
Console.WriteLine($"Проверок: {checks}, расхождений: {failures}");
return failures == 0 ? 0 : 1;


// ---------- Типы предметной области ----------

// Доменное событие: факт, который уже произошёл
public interface IDomainEvent { }

// Событие «заказ оплачен»
public sealed record OrderPaid(Guid OrderId, decimal Amount) : IDomainEvent;

// Строка заказа: тоже value object
public sealed record OrderLine(string Sku, int Quantity, Money Price);

// Value object «деньги»: record проверяет правила в конструкторе
public sealed record Money
{
    public decimal Amount { get; }                                                   // сумма
    public string Currency { get; }                                                  // валюта

    public Money(decimal amount, string currency)                                    // конструктор с проверками
    {
        if (amount < 0) throw new ArgumentOutOfRangeException(nameof(amount));        // отрицательных денег не бывает
        Amount = amount;                                                             // сохраняем сумму
        Currency = currency;                                                         // сохраняем валюту
    }

    public Money Add(Money other)                                                    // сложение двух сумм
    {
        if (other.Currency != Currency)                                              // валюты должны совпадать
            throw new InvalidOperationException("Нельзя складывать " + Currency + " и " + other.Currency);   // иначе — отказ
        return new Money(Amount + other.Amount, Currency);                            // новая сумма, та же валюта
    }

    public override string ToString() => Amount + " " + Currency;                     // удобный вывод
}

// Те же «деньги», но обычным классом — без структурного равенства
public sealed class MoneyAsClass
{
    public decimal Amount { get; }                                                   // сумма
    public string Currency { get; }                                                  // валюта
    public MoneyAsClass(decimal amount, string currency)                             // конструктор
    {
        Amount = amount;                                                             // сохраняем сумму
        Currency = currency;                                                         // сохраняем валюту
    }
}


// Агрегат «заказ»: единственная точка входа к своим позициям
public sealed class Order
{
    private readonly List<OrderLine> _lines = new();                                  // позиции: снаружи недоступны
    private readonly List<IDomainEvent> _events = new();                              // накопленные доменные события

    public Guid Id { get; } = Guid.NewGuid();                                         // идентификатор сущности
    public bool IsPaid { get; private set; }                                          // состояние «оплачен»

    public IReadOnlyCollection<OrderLine> Lines => _lines;                            // наружу — только чтение

    public void AddLine(string sku, int quantity, Money price)                        // добавление позиции
    {
        if (quantity <= 0) throw new ArgumentOutOfRangeException(nameof(quantity));    // количество обязано быть положительным
        if (_lines.Count >= 10) throw new InvalidOperationException("Больше 10 позиций нельзя");   // инвариант агрегата: лимит
        if (_lines.Any(l => l.Sku == sku)) throw new InvalidOperationException("Позиция уже есть: " + sku);   // дубли запрещены
        _lines.Add(new OrderLine(sku, quantity, price));                               // состояние меняется только внутри агрегата
    }

    public decimal Total() =>                                                         // итог по всем позициям
        _lines.Sum(l => l.Price.Amount * l.Quantity);                                 // сумма = цена × количество

    public void Pay(decimal amount)                                                   // оплата заказа
    {
        if (IsPaid) throw new InvalidOperationException("Заказ уже оплачен");          // повторная оплата запрещена
        var expected = Total();                                                       // ожидаемая сумма
        if (amount != expected) throw new InvalidOperationException("Сумма не совпадает");   // оплата не той суммы — отказ
        IsPaid = true;                                                                // фиксируем переход состояния
        _events.Add(new OrderPaid(Id, amount));                                       // событие копится внутри агрегата
    }

    public IReadOnlyList<IDomainEvent> PullEvents()                                   // забрать события и очистить список
    {
        var copy = _events.ToArray();                                                 // наружу отдаём копию, а не сам список
        _events.Clear();                                                              // очищаем: второй раз события не вернутся
        return copy;                                                                  // вызывающий публикует их после сохранения
    }

    public Type GetLinesFieldType() =>                                                // тип внутреннего поля — для проверки снаружи
        typeof(Order).GetField("_lines",                                              // рефлексия по имени поля
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!   // поле приватное и экземплярное
            .FieldType;                                                               // возвращаем его тип
}

