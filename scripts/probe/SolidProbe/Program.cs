// Стенд главы 10 «SOLID: пять принципов, которые чаще нарушают, чем применяют».
//
// Здесь проверяется только то, что воспроизводится прогоном: поведение платформы,
// на котором принципы LSP и ISP видны буквально (ковариантность массивов,
// ReadOnlyCollection, Stream.CanRead/CanWrite, состав интерфейсов), и подмена
// реализации за интерфейсом (DIP). Принцип единственной ответственности и вопрос
// «когда рефакторить» прогоном не проверяются — в главе они разобраны словами.

using System.Collections.ObjectModel;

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

// ---------- 1. LSP нарушен самой платформой: ковариантность массивов ----------
Console.WriteLine("== 1. Ковариантность массивов: string[] выдан за object[] ==");
string[] names = { "ann", "bob" };                                                  // настоящий массив строк
object[] asObjects = names;                                                         // компилятор разрешает: массив ссылочного типа ковариантен
Exception? arrayEx = null;                                                          // сюда попадёт исключение, если оно будет
try
{
    asObjects[0] = 42;                                                              // int в массив строк: компилируется, потому что тип object[]
}
catch (Exception ex)
{
    arrayEx = ex;                                                                   // перехватываем, чтобы показать тип
}
Check("запись int в string[] через object[] бросает ArrayTypeMismatchException",     // ожидание: проверка типа в рантайме
    arrayEx is ArrayTypeMismatchException,                                          // сверяем тип исключения
    arrayEx?.GetType().Name ?? "исключения не было");                               // что получилось фактически
Console.WriteLine("       сообщение: " + (arrayEx?.Message ?? "—"));                // дословный текст от платформы

// ---------- 2. ReadOnlyCollection: интерфейс обещает Add, реализация запрещает ----------
Console.WriteLine("== 2. ReadOnlyCollection<int> и IList<T> ==");
var readOnly = new ReadOnlyCollection<int>(new List<int> { 1, 2, 3 });              // обёртка «только чтение» над обычным списком
Exception? readOnlyEx = null;                                                        // сюда попадёт исключение
try
{
    ((IList<int>)readOnly).Add(4);                                                   // Add объявлен в IList<T>, поэтому вызов компилируется
}
catch (Exception ex)
{
    readOnlyEx = ex;                                                                 // ловим отказ
}
Check("Add у ReadOnlyCollection бросает NotSupportedException",                      // ожидание: отказ в рантайме
    readOnlyEx is NotSupportedException,                                             // сверяем тип
    readOnlyEx?.GetType().Name ?? "не бросило");                                     // что получилось
Check("чтение через тот же интерфейс работает",                                      // второе следствие: чтение разрешено
    ((IList<int>)readOnly)[0] == 1,                                                  // индексный доступ читает элемент
    "readOnly[0] = " + ((IList<int>)readOnly)[0]);                                   // печатаем значение


// ---------- 3. ISP: интерфейсы «читать» и «менять» разделены в самой платформе ----------
Console.WriteLine("== 3. IList<T> против IReadOnlyList<T> ==");
// Имена методов интерфейса вместе с унаследованными: GetMethods() по интерфейсу
// в базовые интерфейсы НЕ заходит, поэтому цепочку обходим через GetInterfaces()
static HashSet<string> Members(Type t) =>
    t.GetInterfaces().Append(t)                                                     // сам интерфейс плюс все базовые
        .SelectMany(i => i.GetMethods())                                            // методы каждого интерфейса
        .Select(m => m.Name)                                                        // только имена
        .ToHashSet();                                                               // без повторов
var listMembers = Members(typeof(IList<int>));                                      // состав IList<T> вместе с унаследованными
var roListMembers = Members(typeof(IReadOnlyList<int>));                            // состав IReadOnlyList<T>
Check("в IList<T> есть Add",                                                        // IList<T> наследует ICollection<T>, где объявлен Add
    listMembers.Contains("Add"),                                                     // проверяем наличие имени
    "имён методов: " + listMembers.Count + " (" + string.Join(", ", listMembers.OrderBy(x => x)) + ")"); // что именно нашлось
Check("в IReadOnlyList<T> нет Add",                                                 // у «только читать» метода записи нет вовсе
    !roListMembers.Contains("Add"),                                                  // проверяем отсутствие
    "имён методов: " + roListMembers.Count + " (" + string.Join(", ", roListMembers.OrderBy(x => x)) + ")"); // что именно нашлось
Check("рефлексия по интерфейсу не видит базовые интерфейсы",                         // ловушка самого reflection API
    typeof(IList<int>).GetMethods().All(m => m.Name != "Add"),                        // прямой вызов Add не находит
    "Add найден только через GetInterfaces()");                                      // пояснение к результату
Check("List<int> реализует оба интерфейса",                                         // один класс может отдавать два уровня доступа
    ViaIList().Count == ViaReadOnly().Count,                                         // оба приведения видят один и тот же список
    "оба приведения работают");                                                      // что проверяли

// Имена get_Count / get_Item в списке — это методы доступа к свойствам, а не отдельные операции
var countOnIList = typeof(IList<int>).GetProperty("Count");                         // прямой поиск по IList<T> — ничего
var countBase = typeof(IList<int>).GetInterfaces()                                  // обходим базовые интерфейсы
    .Select(i => i.GetProperty("Count"))                                            // ищем свойство Count в каждом
    .FirstOrDefault(p => p is not null);                                            // находим в ICollection<T>
Check("свойство Count объявлено в базовом интерфейсе",                               // та же ловушка, что с методами
    countOnIList is null && countBase is not null,                                   // на IList<T> — null, на базовом — есть
    "IList: " + (countOnIList?.PropertyType.Name ?? "null") + ", база: " + countBase!.PropertyType.Name);   // null, int

Check("get_Count — метод доступа к свойству",                                        // аксессоры помечены как специальные
    countBase!.GetGetMethod()!.IsSpecialName,                                        // IsSpecialName = True
    "IsSpecialName: " + countBase!.GetGetMethod()!.IsSpecialName);                   // True

Check("индексатор — свойство Item с одним параметром",                               // this[int] компилируется в Item
    typeof(IList<int>).GetProperty("Item")!.GetIndexParameters().Length == 1,         // у него ровно один параметр — индекс
    "параметров у Item: " + typeof(IList<int>).GetProperty("Item")!.GetIndexParameters().Length);   // 1



// Два приведения одного и того же списка к разным интерфейсам
static List<int> ViaIList()
{
    List<int> list = new() { 1 };                                                   // обычный список
    IList<int> writable = list;                                                      // доступ на чтение и запись
    return (List<int>)writable;                                                      // возвращаем исходный объект
}

static IReadOnlyList<int> ViaReadOnly()
{
    List<int> list = new() { 1 };                                                   // такой же список
    IReadOnlyList<int> readOnlyView = list;                                          // доступ только на чтение
    return readOnlyView;                                                            // возвращаем как IReadOnlyList<T>
}

// ---------- 4. Stream: честно сообщает, что умеет (CanRead / CanWrite) ----------
Console.WriteLine("== 4. Stream.CanRead и CanWrite ==");
using var memory = new MemoryStream();                                              // поток в памяти: читается и пишется
Check("MemoryStream: CanRead = true, CanWrite = true",                               // обе операции доступны
    memory.CanRead && memory.CanWrite,                                               // сверяем оба флага
    $"CanRead={memory.CanRead}, CanWrite={memory.CanWrite}");                         // печатаем фактические значения
var stdout = Console.OpenStandardOutput();                                           // стандартный вывод: только запись
Check("Console.OpenStandardOutput(): CanRead = false",                               // читать из него нельзя
    !stdout.CanRead && stdout.CanWrite,                                              // CanRead ложен, CanWrite истинен
    $"CanRead={stdout.CanRead}, CanWrite={stdout.CanWrite}");                         // печатаем фактические значения

// ---------- 5. LSP на живом примере: квадрат, выданный за прямоугольник ----------
Console.WriteLine("== 5. Наследование, ломающее контракт базового типа ==");
Rectangle rect = new Square();                                                      // квадрат выдан за прямоугольник: классическое нарушение
rect.Width = 5;                                                                     // ставим ширину через базовый тип — вызов уходит в override
rect.Height = 4;                                                                    // ставим высоту через базовый тип
Check("Square через Rectangle не даёт площадь 20",                                  // контракт прямоугольника нарушен
    rect.Area != 20,                                                                // площадь не та, которую обещает базовый тип
    "Area = " + rect.Area);                                                         // что получилось на самом деле
var honest = new Rectangle();                                                       // правильная реализация
honest.Width = 5;                                                                   // та же ширина
honest.Height = 4;                                                                  // та же высота
Check("Rectangle с теми же числами даёт площадь 20",                                // контроль: базовый тип контракт держит
    honest.Area == 20,                                                              // площадь совпала
    "Area = " + honest.Area);                                                       // печатаем значение

// ---------- 6. DIP: вызывающий код знает только интерфейс ----------
Console.WriteLine("== 6. Подмена реализации за интерфейсом ==");
var ctor = typeof(InvoiceService).GetConstructors().Single();                       // у сервиса один конструктор
var paramType = ctor.GetParameters()[0].ParameterType;                              // тип его единственного параметра
Check("InvoiceService принимает интерфейс, а не класс",                             // зависимость направлена на абстракцию
    paramType.IsInterface,                                                          // проверяем, что это интерфейс
    "тип параметра: " + paramType.Name);                                            // печатаем имя типа
var withoutDiscount = new InvoiceService(new NoDiscount()).Total(1000m);            // первая реализация политики
var withDiscount = new InvoiceService(new PercentDiscount(20)).Total(1000m);        // вторая реализация той же политики
Check("одна и та же строка кода даёт разные суммы",                                 // вызывающий код не менялся
    withoutDiscount != withDiscount,                                                // результат зависит от подставленной реализации
    $"{withoutDiscount} и {withDiscount}");                                         // печатаем обе суммы

// Итог: код возврата 0 — все проверки сошлись, 1 — есть расхождения
Console.WriteLine();
Console.WriteLine($"Проверок: {checks}, расхождений: {failures}");
return failures == 0 ? 0 : 1;

// ---------- Типы для проверок 5 и 6 ----------

// Абстракция скидки: контракт, от которого зависит сервис
public interface IDiscountPolicy
{
    decimal Apply(decimal amount);                                                  // единственный метод: применить скидку к сумме
}

// Реализация «без скидки»
public sealed class NoDiscount : IDiscountPolicy
{
    public decimal Apply(decimal amount) => amount;                                 // сумма не меняется
}

// Реализация «процент от суммы»
public sealed class PercentDiscount : IDiscountPolicy
{
    private readonly decimal _percent;                                              // процент хранится в поле
    public PercentDiscount(decimal percent) => _percent = percent;                  // процент приходит в конструкторе
    public decimal Apply(decimal amount) => amount - amount * _percent / 100m;      // возвращаем сумму за вычетом процента
}

// Сервис, зависящий от абстракции: он не знает, какая реализация придёт
public sealed class InvoiceService
{
    private readonly IDiscountPolicy _policy;                                       // зависимость спрятана в поле
    public InvoiceService(IDiscountPolicy policy) => _policy = policy;               // реализация внедряется снаружи
    public decimal Total(decimal amount) => _policy.Apply(amount);                   // вся работа делегируется политике
}

// Прямоугольник: ширина и высота независимы, свойства виртуальные
public class Rectangle
{
    public virtual int Width { get; set; }                                          // ширина: виртуальная, чтобы наследник мог вмешаться
    public virtual int Height { get; set; }                                         // высота: тоже виртуальная
    public int Area => Width * Height;                                               // площадь читает свойства через виртуальные вызовы
}

// Квадрат «по учебнику»: наследуется от прямоугольника, но связан инвариантом
public sealed class Square : Rectangle
{
    public override int Width                                                       // переопределяем ширину
    {
        get => base.Width;                                                          // читаем из базового свойства
        set => base.Width = base.Height = value;                                    // запись меняет и высоту: инвариант квадрата
    }

    public override int Height                                                      // переопределяем высоту
    {
        get => base.Height;                                                         // читаем из базового свойства
        set => base.Height = base.Width = value;                                    // запись меняет и ширину
    }
}

