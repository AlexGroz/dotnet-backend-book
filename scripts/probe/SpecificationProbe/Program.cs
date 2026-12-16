// Стенд главы 7 «Репозиторий и Unit of Work»: что реально делает спецификация поверх EF Core,
// чем IRepositoryBase библиотеки Ardalis.Specification отличается от «универсального репозитория с
// IQueryable» и как scoped-регистрация даёт атомарность. Каждая проверка печатает
// "ok | что проверяли | что получилось"; расхождение меняет код возврата.

using Ardalis.Specification;                             // Specification<T>, IRepositoryBase<T>, ISpecification<T>
using Ardalis.Specification.EntityFrameworkCore;         // WithSpecification, Repository<T>
using Microsoft.EntityFrameworkCore;                     // DbContext, UseSqlite, ToQueryString, SaveChangesAsync
using Microsoft.Extensions.DependencyInjection;          // ServiceCollection, CreateScope, GetRequiredService

var dir = Path.Combine(AppContext.BaseDirectory, "data"); // папка под файл базы рядом с бинарником
Directory.CreateDirectory(dir);                          // создаём её при первом запуске
var dbFile = Path.Combine(dir, "specification.db");      // файл базы
if (File.Exists(dbFile)) File.Delete(dbFile);            // каждый прогон начинаем с чистой базы

var cs = $"Data Source={dbFile}";                        // строка подключения к файлу
var today = new DateTime(2026, 3, 1);                    // «сегодня» для правила просрочки

var fail = 0;                                            // сколько проверок не сошлось
var total = 0;                                           // сколько проверок всего
void Check(string name, bool ok, string got)             // печать и учёт одной проверки
{
    total++;                                             // ещё одна проверка
    Console.WriteLine((ok ? "ok     | " : "ПРОВАЛ | ") + name + " | " + got); // строка отчёта
    if (!ok) fail++;                                     // расхождение попадёт в код возврата
}

DbContextOptions<ShopDb> Opts() => new DbContextOptionsBuilder<ShopDb>()
    .UseSqlite(cs)                                       // тот же файл SQLite
    .Options;                                            // готовые опции

// ---- Исходные данные ----------------------------------------------------------------
await using (var db = new ShopDb(Opts()))                // контекст для начальных данных
{
    await db.Database.EnsureCreatedAsync();              // создаём таблицы Orders и OrderLines
    db.Orders.AddRange(                                  // четыре заказа; просроченные у «иван» — 1 и 2
        new Order { Id = 1, Customer = "иван", Total = 500, DueDate = new(2026, 1, 10), Status = OrderStatus.Open }, // просрочен
        new Order { Id = 2, Customer = "иван", Total = 900, DueDate = new(2026, 2, 10), Status = OrderStatus.Open }, // просрочен
        new Order { Id = 3, Customer = "пётр", Total = 300, DueDate = new(2026, 1, 15), Status = OrderStatus.Open }, // другой клиент
        new Order { Id = 4, Customer = "иван", Total = 100, DueDate = new(2026, 3, 10), Status = OrderStatus.Paid }); // не просрочен
    await db.SaveChangesAsync();                         // INSERT четырёх строк
}

// ---- Что спецификация превращает в SQL ----------------------------------------------
string sqlIvan;                                          // SQL для одного клиента
string sqlPetr;                                          // SQL для другого клиента
await using (var db = new ShopDb(Opts()))                // контекст только для чтения
{
    sqlIvan = db.Orders.WithSpecification(new OverdueOrdersSpec("иван", today)).ToQueryString(); // SQL «иван»
    sqlPetr = db.Orders.WithSpecification(new OverdueOrdersSpec("пётр", today)).ToQueryString(); // SQL «пётр»
}
Console.WriteLine("SQL(иван): " + sqlIvan);              // печатаем, чтобы видеть текст своими глазами
Check("спецификация — это WHERE с параметром",           // именованный запрос остаётся LINQ
    sqlIvan.Contains("WHERE") && sqlIvan.Contains("@__customer_0"),
    sqlIvan.Contains("WHERE") ? "есть WHERE и @__customer_0" : "WHERE не найден");
var whereLine = sqlIvan.Split('\n').First(l => l.Contains("WHERE")); // строка WHERE из первого SQL
Check("в WHERE стоит имя параметра, а не значение",      // значение печатается отдельной строкой .param set
    whereLine.Contains("@__customer_0") && !whereLine.Contains("иван"),
    "WHERE: " + whereLine.Trim());
var selectOnlyIvan = string.Join('\n', sqlIvan.Split('\n').Where(l => !l.StartsWith(".param set"))); // SELECT без строк .param set
var selectOnlyPetr = string.Join('\n', sqlPetr.Split('\n').Where(l => !l.StartsWith(".param set"))); // то же для второго клиента
Check("SELECT один и тот же, различается только значение", // параметризация: план можно переиспользовать
    selectOnlyIvan == selectOnlyPetr && sqlIvan != sqlPetr,
    $"SELECT совпал: {selectOnlyIvan == selectOnlyPetr}, а .param set различается: {sqlIvan != sqlPetr}");

string sqlTop;                                           // SQL для спецификации с Take(1)
await using (var db = new ShopDb(Opts()))                // контекст только для чтения
{
    sqlTop = db.Orders.WithSpecification(new TopOverdueSpec("иван", today, 1)).ToQueryString(); // «первый просроченный»
}
Check("OrderBy и Take уходят в SQL",                     // сортировку и лимит делает база
    sqlTop.Contains("ORDER BY") && sqlTop.Contains("LIMIT"),
    sqlTop.Contains("LIMIT") ? "есть ORDER BY и LIMIT" : "LIMIT не найден");

string sqlLines;                                         // SQL для спецификации с Include
await using (var db = new ShopDb(Opts()))                // контекст только для чтения
{
    sqlLines = db.Orders.WithSpecification(new OverdueWithLinesSpec("иван", today)).ToQueryString(); // заказ + строки
}
Check("Include из спецификации — JOIN в SQL",            // строки подтягиваются одним запросом
    sqlLines.Contains("LEFT JOIN \"OrderLines\""),
    sqlLines.Contains("LEFT JOIN") ? "есть LEFT JOIN \"OrderLines\"" : "JOIN не найден");

// ---- AsNoTracking меняет то, что происходит в ChangeTracker -------------------------
int trackedNoTracking;                                   // записей в трекере после AsNoTracking
int trackedDefault;                                      // записей в трекере без AsNoTracking
int rowsWithLines;                                       // сколько заказов вернула спецификация с Include
await using (var db = new ShopDb(Opts()))                // контекст для AsNoTracking-спецификации
{
    var list = await db.Orders.WithSpecification(new OverdueNoTrackingSpec("иван", today)).ToListAsync(); // 2 заказа
    trackedNoTracking = db.ChangeTracker.Entries().Count(); // AsNoTracking — трекер пуст
    rowsWithLines = list.Count;                          // сколько строк вернулось
}
await using (var db = new ShopDb(Opts()))                // контекст для обычной спецификации
{
    await db.Orders.WithSpecification(new OverdueOrdersSpec("иван", today)).ToListAsync(); // та же выборка
    trackedDefault = db.ChangeTracker.Entries().Count(); // без AsNoTracking — заказы в трекере
}
Check("AsNoTracking в спецификации — трекер пуст",       // чтение без лишних объектов
    trackedNoTracking == 0 && rowsWithLines == 2, $"заказов {rowsWithLines}, записей в ChangeTracker: {trackedNoTracking}");
Check("без AsNoTracking заказы попадают в трекер",       // по умолчанию EF следит за изменениями
    trackedDefault == 2, $"записей в ChangeTracker: {trackedDefault}");

// ---- Что за интерфейс отдаёт библиотека ---------------------------------------------
var repoMethods = typeof(IRepositoryBase<Order>).GetMethods() // методы самого интерфейса
    .Concat(typeof(IRepositoryBase<Order>).GetInterfaces().SelectMany(i => i.GetMethods())) // плюс унаследованных интерфейсов
    .GroupBy(m => m.Name).Select(g => g.First()).ToList(); // по одному на имя
var queryableReturning = repoMethods.Where(m => m.ReturnType.ToString().Contains("IQueryable")).ToList(); // кто отдаёт IQueryable
Check("в IRepositoryBase<T> нет методов с IQueryable",       // абстракция не выпускает LINQ наружу
    queryableReturning.Count == 0,
    $"методов {repoMethods.Count}, с IQueryable — {queryableReturning.Count}: {string.Join(", ", repoMethods.Select(m => m.Name))}");

// ---- Repository<T> из библиотеки выполняет спецификацию -----------------------------
await using (var db = new ShopDb(Opts()))                // контекст для репозитория
{
    var repo = new OrderRepository(db, SpecificationEvaluator.Default); // готовый репозиторий агрегата поверх DbContext
    var list = await repo.ListAsync(new OverdueOrdersSpec("иван", today)); // именованный запрос
    var count = await repo.CountAsync(new OverdueOrdersSpec("иван", today)); // тот же фильтр, COUNT(*) в SQL
    var any = await repo.AnyAsync(new OverdueNoTrackingSpec("иван", today)); // и EXISTS
    Check("Repository.ListAsync(spec) возвращает просроченные", // тот же SQL, что и у WithSpecification
        list.Count == 2 && list.All(o => o.Customer == "иван" && o.Status == OrderStatus.Open) && list.All(o => o.DueDate < today),
        $"заказов {list.Count}, номера: {string.Join(", ", list.Select(o => o.Id))}");
    Check("CountAsync и AnyAsync считает та же спецификация", // один класс запроса — три формы выполнения
        count == 2 && any, $"count={count}, any={any}");
}

// ---- Unit of Work: изменения копятся до SaveChanges ---------------------------------
int beforeSave;                                          // заказов в базе до SaveChanges
int afterSave;                                           // заказов в базе после SaveChanges
await using (var db = new ShopDb(Opts()))                // контекст как единица работы
{
    db.Orders.Add(new Order { Id = 5, Customer = "пётр", Total = 250, DueDate = new(2026, 3, 20), Status = OrderStatus.Open }); // изменение в памяти
    beforeSave = await db.Orders.AsNoTracking().CountAsync(); // в базе всё ещё 4
    await db.SaveChangesAsync();                         // один SaveChanges — одна транзакция
    afterSave = await db.Orders.AsNoTracking().CountAsync(); // теперь 5
}
Check("до SaveChanges изменение в базу не попало",       // UoW копит изменения
    beforeSave == 4 && afterSave == 5, $"до={beforeSave}, после={afterSave}");

// ---- Один SaveChanges: или всё, или ничего ------------------------------------------
bool threw = false;                                      // исключение при сохранении
await using (var db = new ShopDb(Opts()))                // контекст для неудачного сохранения
{
    db.Orders.Add(new Order { Id = 1, Customer = "дубль", Total = 1, DueDate = today, Status = OrderStatus.Open }); // PK 1 уже есть
    db.Orders.Add(new Order { Id = 999, Customer = "новый", Total = 10, DueDate = today, Status = OrderStatus.Open }); // этот должен был пройти
    db.OrderLines.Add(new OrderLine { OrderId = 999, Sku = "A-1", Qty = 1 }); // и его строка
    try { await db.SaveChangesAsync(); }                 // три команды в одной транзакции
    catch (DbUpdateException) { threw = true; }          // конфликт первичного ключа
}
int ordersInDb;                                          // заказов в базе после конфликта
int linesInDb;                                           // строк в базе после конфликта
int order999;                                            // есть ли заказ 999
await using (var db = new ShopDb(Opts()))                // контекст только для чтения
{
    ordersInDb = await db.Orders.AsNoTracking().CountAsync(); // должно остаться 5 (заказ 5 из прошлого блока)
    linesInDb = await db.OrderLines.AsNoTracking().CountAsync(); // строк быть не должно
    order999 = await db.Orders.AsNoTracking().CountAsync(o => o.Id == 999); // заказа 999 нет
}
Check("один SaveChanges — одна транзакция: при ошибке откатывается всё", // атомарность единицы работы
    threw && ordersInDb == 5 && linesInDb == 0 && order999 == 0,
    $"threw={threw}, заказов={ordersInDb}, строк={linesInDb}, заказ999={order999}");

// ---- Контейнер: репозиторий и DbContext живут в одном scope -------------------------
var services = new ServiceCollection();                  // контейнер Microsoft
services.AddDbContext<ShopDb>(o => o.UseSqlite(cs));     // DbContext по умолчанию scoped
services.AddSingleton<ISpecificationEvaluator>(SpecificationEvaluator.Default); // оценщик спецификаций — один на всё
services.AddScoped<IRepositoryBase<Order>, OrderRepository>(); // репозиторий агрегата тоже scoped
await using var provider = services.BuildServiceProvider(); // провайдер (для using — он IDisposable)
IRepositoryBase<Order> repoInScope1A;                        // первый запрос из scope №1
IRepositoryBase<Order> repoInScope1B;                        // второй запрос из того же scope
IRepositoryBase<Order> repoInScope2;                         // запрос из scope №2
ShopDb dbInScope1;                                       // DbContext scope №1
ShopDb dbInScope2;                                       // DbContext scope №2
using (var scope1 = provider.CreateScope())              // «первый HTTP-запрос»
{
    repoInScope1A = scope1.ServiceProvider.GetRequiredService<IRepositoryBase<Order>>(); // репозиторий
    repoInScope1B = scope1.ServiceProvider.GetRequiredService<IRepositoryBase<Order>>(); // тот же тип ещё раз
    dbInScope1 = scope1.ServiceProvider.GetRequiredService<ShopDb>(); // контекст запроса
}
using (var scope2 = provider.CreateScope())              // «второй HTTP-запрос»
{
    repoInScope2 = scope2.ServiceProvider.GetRequiredService<IRepositoryBase<Order>>(); // новый репозиторий
    dbInScope2 = scope2.ServiceProvider.GetRequiredService<ShopDb>(); // новый контекст
}
Check("scoped-репозиторий один на scope и разный между scope", // транзакция — одна на запрос
    ReferenceEquals(repoInScope1A, repoInScope1B) && !ReferenceEquals(repoInScope1A, repoInScope2),
    $"внутри scope один: {ReferenceEquals(repoInScope1A, repoInScope1B)}, между scope разные: {!ReferenceEquals(repoInScope1A, repoInScope2)}");
Check("scoped DbContext один на scope и разный между scope", // тот же вывод для единицы работы
    !ReferenceEquals(dbInScope1, dbInScope2), $"DbContext разных scope совпадают: {ReferenceEquals(dbInScope1, dbInScope2)}");

Console.WriteLine($"итого: проверок {total}, провалов {fail}"); // сводка прогона
return fail == 0 ? 0 : 1;                                // код возврата виден в скрипте-обёртке

// ---- Спецификации: запрос как класс ---------------------------------------------------
public sealed class OverdueOrdersSpec : Specification<Order> // именованный запрос «просроченные заказы клиента»
{
    public OverdueOrdersSpec(string customer, DateTime today) // параметры — только нужные правила
    {
        Query.Where(o => o.Customer == customer && o.DueDate < today && o.Status == OrderStatus.Open); // правило просрочки
        Query.OrderBy(o => o.Total);                     // порядок: сначала дешёвые
    }
}

public sealed class TopOverdueSpec : Specification<Order> // тот же запрос плюс лимит строк
{
    public TopOverdueSpec(string customer, DateTime today, int take) // сколько строк вернуть
    {
        Query.Where(o => o.Customer == customer && o.DueDate < today && o.Status == OrderStatus.Open); // правило просрочки
        Query.OrderBy(o => o.Total);                     // порядок
        Query.Take(take);                                // лимит — уходит в SQL как LIMIT
    }
}

public sealed class OverdueWithLinesSpec : Specification<Order> // просроченные вместе со строками
{
    public OverdueWithLinesSpec(string customer, DateTime today) // тот же фильтр
    {
        Query.Where(o => o.Customer == customer && o.DueDate < today && o.Status == OrderStatus.Open); // правило просрочки
        Query.Include(o => o.Lines);                     // подтянуть строки одним JOIN
    }
}

public sealed class OverdueNoTrackingSpec : Specification<Order> // просроченные без отслеживания
{
    public OverdueNoTrackingSpec(string customer, DateTime today) // тот же фильтр, другой режим чтения
    {
        Query.Where(o => o.Customer == customer && o.DueDate < today && o.Status == OrderStatus.Open); // правило просрочки
        Query.AsNoTracking();                            // не класть сущности в ChangeTracker
    }
}

// ---- Репозиторий агрегата: наследник RepositoryBase<T> ---------------------------------
public sealed class OrderRepository(ShopDb db, ISpecificationEvaluator evaluator) // репозиторий только для Order
    : RepositoryBase<Order>(db, evaluator)            // всё, что нужно: ListAsync(spec), AddAsync, DeleteAsync, SaveChangesAsync
{
    // своего кода нет: базовый класс уже выполняет спецификации, а доменных методов можно добавить
}

// ---- Модель и контекст ----------------------------------------------------------------
public enum OrderStatus { Open, Paid }                   // статус заказа в стенде

public sealed class Order                                 // заказ — агрегат
{
    public int Id { get; set; }                          // ключ
    public string Customer { get; set; } = "";           // клиент
    public int Total { get; set; }                       // сумма; int, чтобы SQLite мог её сортировать
    public DateTime DueDate { get; set; }                // срок оплаты
    public OrderStatus Status { get; set; }              // открыт / оплачен
    public List<OrderLine> Lines { get; set; } = new();  // строки заказа
}

public sealed class OrderLine                            // строка заказа
{
    public int Id { get; set; }                          // ключ
    public int OrderId { get; set; }                     // ссылка на заказ
    public string Sku { get; set; } = "";                // товар
    public int Qty { get; set; }                         // количество
}

public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options) // контекст стенда
{
    public DbSet<Order> Orders => Set<Order>();          // таблица заказов
    public DbSet<OrderLine> OrderLines => Set<OrderLine>(); // таблица строк
}
