// Стенд главы «Строитель»: классический Builder с директором, Fluent Builder с дефолтами и валидацией,
// цена сборки в аллокациях и времени, встроенные Builder'ы .NET (ConfigurationBuilder, WebApplicationBuilder,
// ModelBuilder EF Core), FluentValidation как fluent-построитель правил и StringBuilder как «не тот» Builder.
// Каждая проверка печатает "ok | что проверяли | что получилось"; расхождение меняет код возврата.
using System.Diagnostics;                               // Stopwatch: замер времени сборки
using System.Text;                                      // StringBuilder: fluent-интерфейс без паттерна Builder
using FluentValidation;                                 // AbstractValidator: построитель правил валидации
using Microsoft.EntityFrameworkCore;                    // DbContext, ModelBuilder: конфигурация модели
using Microsoft.Extensions.Configuration;               // ConfigurationBuilder: сборка конфигурации
using Microsoft.Extensions.DependencyInjection;         // GetRequiredService: сервис из контейнера

var fail = 0;                                           // сколько проверок не сошлось
var total = 0;                                          // сколько проверок всего
void Check(string name, bool ok, string got)            // единый формат вывода любой проверки
{
    total++;                                            // ещё одна проверка
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} | {name} | {got}"); // печатаем результат строкой
    if (!ok) fail++;                                    // расхождение попадёт в код возврата
}

Console.WriteLine("== разминка: классический Builder с директором ==");

var html = new ReportDirector(new HtmlReportBuilder()).Build();   // директор ведёт сборку по шагам
Check("директор задаёт порядок шагов, а не клиент",               // шаги идут Title → Body → Footer
    html == "<h1>Отчёт</h1><p>Продажи выросли</p><footer>2024</footer>", // ожидаемый HTML
    html);                                             // фактическая строка

var text = new ReportDirector(new TextReportBuilder()).Build();   // тот же директор, другой строитель
Check("директор не знает конкретный Builder: тот же сценарий, другой формат", // сценарий один на всех
    text == "Отчёт\nПродажи выросли\n2024",            // ожидаемый простой текст
    text.Replace("\n", " / "));                        // факт в одну строку

var shortHtml = new ReportDirector(new HtmlReportBuilder()).BuildShortReport(); // второй рецепт директора: без подвала
Check("директор хранит несколько рецептов: BuildShortReport() без подвала", // состав и порядок шагов — у директора
    shortHtml == "<h1>Отчёт</h1><p>Продажи выросли</p>" && shortHtml != html, // Title и Body, Footer не вызывался
    shortHtml);                                        // фактическая строка

Console.WriteLine("== Fluent Builder: дефолты, точечная настройка, валидация ==");

var defaults = new OrderBuilder().Build();                        // все поля — из дефолтов билдера
Check("дефолты: Build() без шагов даёт валидный заказ",           // «простыня» аргументов не нужна
    defaults is { Id: 1, Customer: "Анна", City: "Москва", Status: "new", Total: 100m, IsPaid: false }
    && defaults.Note is null,                                     // заметки по умолчанию нет
    $"id={defaults.Id} customer={defaults.Customer} status={defaults.Status} total={defaults.Total}");

var paid = new OrderBuilder().WithTotal(1500m).WithStatus("paid").WithPaid(true).Build(); // три шага из восьми
Check("точечная настройка: меняется только то, что указали",       // остальные поля остались дефолтными
    paid.Total == 1500m && paid.Status == "paid" && paid.IsPaid && paid.Customer == "Анна",
    $"total={paid.Total} status={paid.Status} paid={paid.IsPaid} customer={paid.Customer}");

var error = "исключения не было";                                 // сообщение валидации
try { new OrderBuilder().WithTotal(-5m).Build(); }                // отрицательная сумма — нарушение
catch (InvalidOperationException ex) { error = ex.Message; }      // ловим и запоминаем текст
Check("валидация в Build(): отрицательная сумма не пропускается",  // проверка живёт в одной точке — Build
    error.Contains("Total"), $"сообщение: {error}");

var b = new OrderBuilder();                                       // один билдер на две сборки
var first = b.Build();                                            // снимок №1: total = 100
b.WithTotal(999m);                                                // мутируем билдер
var second = b.Build();                                           // снимок №2: total = 999
Check("Build() создаёт новый объект: ранее собранный не изменился", // Build — снимок состояния
    first.Total == 100m && second.Total == 999m && !ReferenceEquals(first, second),
    $"first={first.Total} second={second.Total} same={ReferenceEquals(first, second)}");

var chained = new OrderBuilder();                                 // мутабельный fluent-билдер
var draft1 = chained;                                             // «первый черновик» — та же ссылка
var draft2 = chained.WithTotal(5m);                               // WithTotal возвращает this
Check("ловушка: WithTotal возвращает this, два черновика — один объект", // цепочка не создаёт копий
    ReferenceEquals(draft1, draft2),                              // это не копия
    $"ReferenceEquals={ReferenceEquals(draft1, draft2)}");

Console.WriteLine("== цена: аллокации и время ==");

const int N = 200_000;                                            // сколько сборок в замере
var sink = new Order[1];                                          // сюда кладём результат, чтобы JIT не выбросил работу
var ctorAlloc = AllocPerIter(N, () => new Order(1, "Анна", "Москва", "new", 100m, null, false, new DateOnly(2024, 1, 10))); // конструктор на 8 параметров
var fluentAlloc = AllocPerIter(N, () => new OrderBuilder().WithTotal(100m).Build()); // новый builder на каждую сборку
var sharedBuilder = new OrderBuilder();                           // один билдер на все итерации
var reusedAlloc = AllocPerIter(N, () => sharedBuilder.Build());   // только объект, без нового builder'а
var source = new Order(1, "Анна", "Москва", "new", 100m, null, false, new DateOnly(2024, 1, 10)); // образец для with
var withAlloc = AllocPerIter(N, () => source with { Total = 200m }); // копия записи через with
Check("аллокации: конструктор с восемью параметрами — одна аллокация", // ноль лишних объектов
    ctorAlloc is > 0 and < 200, $"конструктор {ctorAlloc} Б на объект");
Check("аллокации: Fluent Builder с новым builder'ом на сборку дороже конструктора", // платим за сам builder
    fluentAlloc > ctorAlloc, $"builder {fluentAlloc} Б против конструктора {ctorAlloc} Б");
Check("аллокации: переиспользованный builder добавляет только объект", // Build() не аллоцирует лишнего
    reusedAlloc == ctorAlloc, $"переиспользованный {reusedAlloc} Б, конструктор {ctorAlloc} Б");
Check("аллокации: record with даёт копию ценой одного объекта, без builder'а", // запись — тоже «строитель копии»
    withAlloc == ctorAlloc, $"with {withAlloc} Б, конструктор {ctorAlloc} Б");

var ctorMs = MsPer(N, () => new Order(1, "Анна", "Москва", "new", 100m, null, false, new DateOnly(2024, 1, 10))); // время конструктора
var fluentMs = MsPer(N, () => new OrderBuilder().WithTotal(100m).Build()); // время fluent-сборки
Check("время: Fluent Builder медленнее конструктора, но не на порядок", // порог заведомо грубый: замер шумный
    fluentMs <= ctorMs * 10 + 50, $"конструктор {ctorMs:0.0} мс, builder {fluentMs:0.0} мс на {N} сборок");

Console.WriteLine("== ConfigurationBuilder: конфигурация собирается тем же паттерном ==");

var configuration = new ConfigurationBuilder()                    // fluent-интерфейс из BCL
    .AddInMemoryCollection(new Dictionary<string, string?> { ["Shop:Name"] = "Первый магазин", ["Shop:Currency"] = "EUR" }) // источник №1
    .AddInMemoryCollection(new Dictionary<string, string?> { ["Shop:Name"] = "Второй магазин" }) // источник №2: перекрывает ключ
    .Build();                                                     // Build() собирает источники в один объект
Check("ConfigurationBuilder: побеждает последний добавленный источник", // порядок Add... важен
    configuration["Shop:Name"] == "Второй магазин" && configuration["Shop:Currency"] == "EUR", // Name из №2, Currency только в №1
    $"Name={configuration["Shop:Name"]}, Currency={configuration["Shop:Currency"]}");
Check("ConfigurationBuilder: Build() возвращает IConfigurationRoot", // тип результата
    configuration is IConfigurationRoot, configuration.GetType().Name);

Console.WriteLine("== WebApplicationBuilder: хост приложения собирается так же ==");

var builder = WebApplication.CreateBuilder(new string[0]);        // тот самый builder из Program.cs
builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Shop:Name"] = "Магазин из хоста" }); // настройка до Build()
builder.Services.AddSingleton(new ShopSettings(builder.Configuration["Shop:Name"] ?? "?")); // сервис регистрируется до Build()
var nameBeforeBuild = builder.Configuration["Shop:Name"];        // конфигурация доступна уже у строителя
await using var app = builder.Build();                            // Build() собирает контейнер и конвейер
var settings = app.Services.GetRequiredService<ShopSettings>();  // сервис доступен только после Build()
Check("WebApplicationBuilder: конфигурация читается у строителя до Build()", // builder.Configuration — уже рабочий
    nameBeforeBuild == "Магазин из хоста", $"Shop:Name={nameBeforeBuild}");
Check("WebApplicationBuilder: сервисы, добавленные до Build(), доступны после", // контейнер собран Build()
    settings.Name == "Магазин из хоста", $"ShopSettings: {settings.Name}");
Check("WebApplicationBuilder: окружение по умолчанию — Production", // EnvironmentName без настройки
    builder.Environment.EnvironmentName == "Production", builder.Environment.EnvironmentName);

Console.WriteLine("== ModelBuilder EF Core: конфигурация модели — тоже сборка ==");

var dbOptions = new DbContextOptionsBuilder<ShopDb>()              // опции контекста
    .UseSqlite("Data Source=:memory:")                             // SQLite в памяти: реальная база не нужна
    .Options;                                                      // собираем опции
using var db = new ShopDb(dbOptions);                              // контекст строит модель через OnModelCreating
var entity = db.Model.FindEntityType(typeof(DbOrder))!;            // метаданные сущности
var note = entity.FindProperty(nameof(DbOrder.Note))!;             // свойство Note
var amount = entity.FindProperty(nameof(DbOrder.Total))!;          // свойство Total
var key = entity.FindProperty(nameof(DbOrder.Id))!;                // свойство Id
Check("ModelBuilder: HasMaxLength(200) попало в метаданные модели", // Fluent API из OnModelCreating
    note.GetMaxLength() == 200, $"Note.GetMaxLength()={note.GetMaxLength()}");
Check("ModelBuilder: HasPrecision(10, 2) попало в метаданные модели", // decimal с точностью и масштабом
    amount.GetPrecision() == 10 && amount.GetScale() == 2, $"Precision={amount.GetPrecision()}, Scale={amount.GetScale()}");
Check("ModelBuilder: незатронутое свойство осталось без ограничения", // настраивается только то, что указали
    key.GetMaxLength() is null, $"Id.GetMaxLength()={key.GetMaxLength()?.ToString() ?? "null"}");

Console.WriteLine("== FluentValidation: тот же fluent-стиль в прод-валидации ==");

var validator = new OrderValidator();                              // построитель правил для Order
var green = new Order(1, "Анна", "Москва", "new", 100m, null, false, new DateOnly(2024, 1, 10)); // валидный заказ
var valid = validator.Validate(green);                             // проверяем валидный
Check("FluentValidation: валидный заказ — IsValid=True, ошибок 0",
    valid.IsValid && valid.Errors.Count == 0, $"IsValid={valid.IsValid}, ошибок={valid.Errors.Count}");

var red = validator.Validate(new Order(1, "Анна", "Москва", "new", -5m, null, false, new DateOnly(2024, 1, 10))); // сумма < 0
Check("FluentValidation: отрицательная сумма — ошибка на свойстве Total",
    !red.IsValid && red.Errors.Count == 1 && red.Errors[0].PropertyName == "Total",
    $"{red.Errors[0].PropertyName}: {red.Errors[0].ErrorMessage}");

var two = validator.Validate(new Order(1, "Анна", "Москва", "draft", -5m, null, false, new DateOnly(2024, 1, 10))); // два нарушения
Check("FluentValidation: два нарушения — две ошибки за один вызов",
    !two.IsValid && two.Errors.Count == 2, $"ошибок={two.Errors.Count}: {string.Join(", ", two.Errors.Select(e => e.PropertyName))}");

var validateAlloc = AllocValidate(N, validator, green);            // байт на одну валидацию
Check("FluentValidation: Validate() создаёт результат, а не только читает объект",
    validateAlloc > 0, $"байт на валидацию: {validateAlloc}");

Console.WriteLine("== StringBuilder: fluent-интерфейс, но не Builder ==");

var sb = new StringBuilder();                                      // изменяемая строка-буфер
var returned = sb.Append("Отчёт").Append(' ').Append(2024);        // Append возвращает тот же объект
Check("StringBuilder: Append возвращает this — это буфер, а не сборка объекта",
    ReferenceEquals(sb, returned) && sb.ToString() == "Отчёт 2024", // тот же экземпляр и готовая строка
    $"тот же={ReferenceEquals(sb, returned)}, строка='{sb}'");

Console.WriteLine($"\nитог: {total - fail} из {total} проверок сошлись"); // сводка прогона
return fail == 0 ? 0 : 1;                               // ненулевой код возврата при расхождении

long AllocPerIter(int n, Func<Order> make)              // аллокации на одну сборку Order, байт
{
    sink[0] = make();                                   // прогрев: JIT и статические поля
    var before = GC.GetAllocatedBytesForCurrentThread(); // байты до замера
    for (var i = 0; i < n; i++) sink[0] = make();        // n сборок, результат не теряется
    return (GC.GetAllocatedBytesForCurrentThread() - before) / n; // байт на одну сборку
}

double MsPer(int n, Func<Order> make)                   // время n сборок Order, миллисекунды
{
    for (var i = 0; i < 1000; i++) sink[0] = make();     // прогрев перед таймером
    var sw = Stopwatch.StartNew();                       // включаем таймер
    for (var i = 0; i < n; i++) sink[0] = make();        // n сборок
    sw.Stop();                                           // останавливаем таймер
    return sw.Elapsed.TotalMilliseconds;                 // миллисекунды на n сборок
}

long AllocValidate(int n, OrderValidator v, Order order) // аллокации на одну валидацию, байт
{
    v.Validate(order);                                   // прогрев
    var before = GC.GetAllocatedBytesForCurrentThread(); // байты до замера
    for (var i = 0; i < n; i++) v.Validate(order);       // n валидаций
    return (GC.GetAllocatedBytesForCurrentThread() - before) / n; // байт на валидацию
}

interface IReportBuilder                                     // абстрактный строитель: шаги сборки
{
    void Title(string value);                                // шаг 1 — заголовок
    void Body(string value);                                 // шаг 2 — тело
    void Footer(string value);                               // шаг 3 — подвал
    string Build();                                          // финальный шаг — результат
}

sealed class ReportDirector                                  // директор: один сценарий сборки на всех
{
    private readonly IReportBuilder _builder;                // конкретный строитель
    public ReportDirector(IReportBuilder builder) => _builder = builder; // строитель приходит снаружи
    public string Build()                                    // директор сам решает порядок шагов
    {
        _builder.Title("Отчёт");                             // сначала заголовок
        _builder.Body("Продажи выросли");                    // затем тело
        _builder.Footer("2024");                             // и в конце подвал
        return _builder.Build();                             // готовый результат
    }

    public string BuildShortReport()                         // второй рецепт: короткий отчёт — только Title и Body
    {
        _builder.Title("Отчёт");                             // тот же заголовок
        _builder.Body("Продажи выросли");                    // то же тело
        return _builder.Build();                             // подвал не вызывался — в отчёте его нет
    }
}

sealed class HtmlReportBuilder : IReportBuilder             // конкретный строитель: HTML
{
    private readonly List<string> _parts = [];               // детали по порядку вызовов — как их добавили
    public void Title(string v) => _parts.Add($"<h1>{v}</h1>"); // заголовок в теге h1
    public void Body(string v) => _parts.Add($"<p>{v}</p>");     // тело в теге p
    public void Footer(string v) => _parts.Add($"<footer>{v}</footer>"); // подвал в теге footer
    public string Build() => string.Join("", _parts);        // склейка в порядке вызовов
}

sealed class TextReportBuilder : IReportBuilder             // второй строитель: простой текст
{
    private readonly List<string> _parts = [];               // те же детали по порядку
    public void Title(string v) => _parts.Add(v);            // без разметки
    public void Body(string v) => _parts.Add(v);             // без разметки
    public void Footer(string v) => _parts.Add(v);           // без разметки
    public string Build() => string.Join("\n", _parts);      // склейка через перевод строки
}

// объект сборки: восемь полей — заголовок, клиент, город, статус, сумма, заметка, оплата, дата
public sealed record Order(
    int Id, string Customer, string City, string Status,
    decimal Total, string? Note, bool IsPaid, DateOnly CreatedAt);

public sealed class OrderBuilder                             // Fluent Builder: дефолты, шаги, валидация
{
    private int _id = 1;                                     // дефолт: номер заказа
    private string _customer = "Анна";                       // дефолт: клиент
    private string _city = "Москва";                         // дефолт: город
    private string _status = "new";                          // дефолт: статус
    private decimal _total = 100m;                           // дефолт: сумма
    private string? _note;                                   // дефолт: заметки нет
    private bool _isPaid;                                    // дефолт: не оплачен
    private DateOnly _createdAt = new(2024, 1, 10);          // дефолт: дата

    public OrderBuilder WithId(int v) { _id = v; return this; }                    // шаг: номер
    public OrderBuilder WithCustomer(string v) { _customer = v; return this; }     // шаг: клиент
    public OrderBuilder WithCity(string v) { _city = v; return this; }             // шаг: город
    public OrderBuilder WithStatus(string v) { _status = v; return this; }         // шаг: статус
    public OrderBuilder WithTotal(decimal v) { _total = v; return this; }          // шаг: сумма
    public OrderBuilder WithNote(string? v) { _note = v; return this; }            // шаг: заметка
    public OrderBuilder WithPaid(bool v) { _isPaid = v; return this; }             // шаг: признак оплаты
    public OrderBuilder WithCreatedAt(DateOnly v) { _createdAt = v; return this; } // шаг: дата

    public Order Build()                                     // финальный шаг: проверка и сборка
    {
        if (_total < 0) throw new InvalidOperationException("Total не может быть отрицательным"); // валидация: сумма
        if (string.IsNullOrWhiteSpace(_customer)) throw new InvalidOperationException("Customer не может быть пустым"); // валидация: клиент
        if (string.IsNullOrWhiteSpace(_city)) throw new InvalidOperationException("City не может быть пустым"); // валидация: город
        // …остальные проверки инвариантов устроены так же
        return new Order(_id, _customer, _city, _status, _total, _note, _isPaid, _createdAt); // новый объект
    }
}

public sealed record ShopSettings(string Name);              // сервис, собранный до Build() хоста

public sealed class DbOrder                                  // сущность EF Core для ModelBuilder
{
    public int Id { get; set; }                              // первичный ключ
    public decimal Total { get; set; }                       // сумма: получит precision и scale
    public string? Note { get; set; }                        // заметка: получит максимальную длину
}

public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options) // контекст
{
    public DbSet<DbOrder> Orders => Set<DbOrder>();          // таблица заказов
    protected override void OnModelCreating(ModelBuilder modelBuilder) // здесь и работает ModelBuilder
    {
        modelBuilder.Entity<DbOrder>().Property(o => o.Note).HasMaxLength(200);  // длина строки — 200
        modelBuilder.Entity<DbOrder>().Property(o => o.Total).HasPrecision(10, 2); // decimal(10, 2)
    }
}

public sealed class OrderValidator : AbstractValidator<Order> // построитель правил для Order
{
    public OrderValidator()                                  // правила задаются fluent-цепочкой
    {
        RuleFor(o => o.Total).GreaterThan(0m).WithMessage("Сумма должна быть больше нуля"); // правило №1
        RuleFor(o => o.Status).Must(s => s is "new" or "paid").WithMessage("Статус: new или paid"); // правило №2
        RuleFor(o => o.Note).MaximumLength(200).When(o => o.Note is not null); // правило №3: только если заметка есть
    }
}
