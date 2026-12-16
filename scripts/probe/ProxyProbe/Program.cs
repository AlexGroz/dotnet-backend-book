// Стенд главы «Прокси (Заместитель)»: кэширующий, защитный и ленивый прокси, контраст с декоратором,
// DispatchProxy, Castle DynamicProxy, EF Core Lazy Loading Proxies на SQLite и цена прокси-вызова.
// Каждая проверка печатает "ok | что проверяли | что получилось"; расхождение меняет код возврата.
using System.Diagnostics;                               // Stopwatch: время прокси-вызова
using System.Reflection;                                // MethodInfo: сигнатура перехваченного метода
using Castle.DynamicProxy;                              // ProxyGenerator, IInterceptor, IInvocation
using Microsoft.EntityFrameworkCore;                    // DbContext, UseSqlite, UseLazyLoadingProxies
using Microsoft.Extensions.DependencyInjection;         // ServiceCollection, BuildServiceProvider

var fail = 0;                                           // сколько проверок не сошлось
var total = 0;                                          // сколько проверок всего
void Check(string name, bool ok, string got)            // единый формат вывода любой проверки
{
    total++;                                            // ещё одна проверка
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} | {name} | {got}"); // печатаем результат строкой
    if (!ok) fail++;                                    // расхождение попадёт в код возврата
}

Console.WriteLine("== кэширующий прокси: попадание, промах, TTL ==");

var real = new RealPriceCatalog();                      // настоящий сервис — считаем его вызовы
var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero); // управляемые часы вместо UtcNow
var cache = new CachingPriceProxy(real, () => now, TimeSpan.FromSeconds(30)); // прокси с TTL 30 секунд

var first = cache.GetPrice("A-1");                      // первый вызов: кэш пуст
Check("первый вызов идёт в реальный сервис",           // прокси обязан делегировать промах
    first == 1990m && real.Calls == 1,                  // цена из реального сервиса, вызов ровно один
    $"price={first} calls={real.Calls}");               // фактические значения

var second = cache.GetPrice("A-1");                     // второй вызов того же ключа
Check("повторный вызов берётся из кэша",                // реальный сервис не вызывается
    second == 1990m && real.Calls == 1 && cache.Hits == 1, // цена та же, вызовов по-прежнему один
    $"price={second} calls={real.Calls} hits={cache.Hits}"); // фактическое состояние

var other = cache.GetPrice("B-2");                      // другой ключ — другой промах
Check("другой ключ — снова вызов реального",            // кэш хранит запись на каждый ключ
    other == 350m && real.Calls == 2,                   // цена B-2 из сервиса, вызовов два
    $"price={other} calls={real.Calls}");               // фактические значения

now = now.AddSeconds(31);                               // переводим часы за границу TTL
var expired = cache.GetPrice("A-1");                    // запись протухла — прокси идёт в сервис
Check("после TTL — снова вызов реального",              // срок жизни записи кэша
    expired == 1990m && real.Calls == 3 && cache.Hits == 1, // третий вызов сервиса, попаданий всё ещё одно
    $"price={expired} calls={real.Calls} hits={cache.Hits}"); // фактические значения

Console.WriteLine("== защитный прокси: решение до вызова реального ==");

var guarded = new RealPriceCatalog();                   // тот же реальный сервис под защитой
var guest = new ProtectionPriceProxy(guarded, "guest"); // прокси с ролью гостя
UnauthorizedAccessException? denied = null;             // сюда попадёт отказ, если он есть
try
{
    guest.GetPrice("A-1");                              // гостю цены недоступны
}
catch (UnauthorizedAccessException ex)                  // прокси отказывает до вызова реального
{
    denied = ex;                                        // запоминаем исключение
}
Check("гость: UnauthorizedAccessException, реальный сервис не вызван", // отказ — на входе в прокси
    denied is not null && guarded.Calls == 0,           // исключение есть, вызовов реального нет
    $"{denied?.GetType().Name}, calls={guarded.Calls}"); // фактический тип исключения и счётчик

var admin = new ProtectionPriceProxy(guarded, "admin"); // тот же сервис, роль администратора
var allowed = admin.GetPrice("A-1");                    // администратору можно
Check("администратор: вызов прошёл",                    // прокси пропускает разрешённого
    allowed == 1990m && guarded.Calls == 1,             // цена получена, реальный вызван один раз
    $"price={allowed} calls={guarded.Calls}");          // фактические значения

Console.WriteLine("== ленивый прокси: реальный объект создаётся при первом обращении ==");

var created = 0;                                        // счётчик созданий реального объекта
var lazyReal = new RealPriceCatalog();                  // сам объект готов, но прокси его ещё не взял
var lazy = new LazyPriceProxy(() => { created++; return lazyReal; }); // фабрика реального — внутри прокси
Check("до первого вызова конструктор реального не вызывался", // прокси создан, реального ещё нет
    created == 0 && lazy.Real is null,                  // ни одного создания, поле пустое
    $"created={created} Real={lazy.Real?.GetType().Name ?? "null"}"); // фактическое состояние

var lazyFirst = lazy.GetPrice("A-1");                   // первый вызов — прокси создаёт реальный
Check("первый вызов создаёт реальный объект",           // создание происходит внутри метода
    lazyFirst == 1990m && created == 1,                 // цена получена, созданий одно
    $"price={lazyFirst} created={created}");            // фактические значения

var lazySecond = lazy.GetPrice("B-2");                  // второй вызов — реальный уже есть
Check("второй вызов — тот же экземпляр",                // прокси хранит созданный объект
    lazySecond == 350m && created == 1 && ReferenceEquals(lazy.Real, lazyReal), // созданий всё ещё одно
    $"price={lazySecond} created={created} тот же={ReferenceEquals(lazy.Real, lazyReal)}"); // фактические значения

Console.WriteLine("== прокси и декоратор: одна форма, разный смысл ==");

var decReal = new RealPriceCatalog();                   // реальный сервис под декоратором
var log = new List<string>();                           // журнал декоратора
IPriceCatalog decorated = new LoggingDecorator(decReal, log); // декоратор того же интерфейса
decorated.GetPrice("A-1");                              // первый вызов
decorated.GetPrice("A-1");                              // второй вызов
var proxReal = new RealPriceCatalog();                  // отдельный реальный сервис под прокси
IPriceCatalog cached = new CachingPriceProxy(proxReal, () => DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1)); // кэширующий прокси
cached.GetPrice("A-1");                                 // первый вызов — промах
cached.GetPrice("A-1");                                 // второй вызов — попадание
Check("декоратор пропускает оба вызова, прокси — только первый", // форма одна, поведение разное
    decReal.Calls == 2 && proxReal.Calls == 1 && log.Count == 2, // декоратор: 2 вызова, прокси: 1
    $"декоратор calls={decReal.Calls} прокси calls={proxReal.Calls} log={log.Count}"); // фактические значения
Check("оба — реализации одного IPriceCatalog",          // интерфейс не отличает прокси от декоратора
    decorated is IPriceCatalog && cached is IPriceCatalog, // тип снаружи один и тот же
    $"{decorated.GetType().Name}, {cached.GetType().Name}"); // фактические имена типов

Console.WriteLine("== прокси в DI: singleton-кэш против transient ==");

var services = new ServiceCollection();                 // контейнер, как в приложении
services.AddSingleton<RealPriceCatalog>();              // реальный сервис — один на приложение
services.AddSingleton<IPriceCatalog>(sp => new CachingPriceProxy( // прокси-синглтон: кэш один на всех
    sp.GetRequiredService<RealPriceCatalog>(), () => DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1))); // фабрика с реальным из контейнера
using var provider = services.BuildServiceProvider();   // собираем контейнер
var fromDi = provider.GetRequiredService<IPriceCatalog>(); // первый резолв
var fromDi2 = provider.GetRequiredService<IPriceCatalog>(); // второй резолв — тот же прокси
var realInside = provider.GetRequiredService<RealPriceCatalog>(); // реальный сервис из контейнера
fromDi.GetPrice("A-1");                                 // промах кэша
fromDi2.GetPrice("A-1");                                // попадание в общий кэш
Check("AddSingleton с фабрикой: один прокси и один кэш на приложение", // кэш живёт в прокси-синглтоне
    ReferenceEquals(fromDi, fromDi2) && realInside.Calls == 1, // прокси один, реальный вызван один раз
    $"{fromDi.GetType().Name}, тот же экземпляр={ReferenceEquals(fromDi, fromDi2)}, calls={realInside.Calls}"); // фактические значения

var transient = new ServiceCollection();                // второй контейнер — с transient-прокси
transient.AddSingleton<RealPriceCatalog>();             // реальный сервис тот же
transient.AddTransient<IPriceCatalog>(sp => new CachingPriceProxy( // новый прокси на каждый резолв
    sp.GetRequiredService<RealPriceCatalog>(), () => DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1))); // и, значит, новый пустой кэш
using var tp = transient.BuildServiceProvider();        // собираем второй контейнер
var t1 = tp.GetRequiredService<IPriceCatalog>();        // первый прокси
var t2 = tp.GetRequiredService<IPriceCatalog>();        // второй прокси
t1.GetPrice("A-1");                                     // промах первого кэша
t2.GetPrice("A-1");                                     // промах второго кэша
Check("transient-прокси: у каждого свой кэш, реальный вызван дважды", // кэш не делится между экземплярами
    tp.GetRequiredService<RealPriceCatalog>().Calls == 2, // реальный сервис вызван и первым, и вторым прокси
    $"calls={tp.GetRequiredService<RealPriceCatalog>().Calls}"); // фактическое значение

Console.WriteLine("== DispatchProxy: прокси-тип генерируется в рантайме ==");

var dpReal = new RealPriceCatalog();                    // реальный сервис для интерфейсного прокси
var dp = CachingDispatchProxy.Wrap(dpReal);             // DispatchProxy.Create<IPriceCatalog, CachingDispatchProxy>()
var dpState = (CachingDispatchProxy)(object)dp;         // сгенерированный тип наследует класс-перехватчик
Check("сгенерированный тип — наследник перехватчика, а не он сам", // тип создаётся в рантайме
    dp.GetType() != typeof(CachingDispatchProxy) && dp is IPriceCatalog, // но интерфейс снаружи тот же
    $"{dp.GetType().Name}, базовый={dp.GetType().BaseType?.Name}"); // фактическое имя типа

var dpFirst = dp.GetPrice("A-1");                       // первый вызов: промах кэша перехватчика
var dpSecond = dp.GetPrice("A-1");                      // второй вызов: попадание
Check("кэш на стороне перехватчика: два вызова — один реальный", // Invoke решает, вызывать ли реальный
    dpFirst == 1990m && dpSecond == 1990m && dpReal.Calls == 1, // оба ответа равны, реальный вызван один раз
    $"price={dpFirst}/{dpSecond} calls={dpReal.Calls}"); // фактические значения

Check("Invoke получил MethodInfo.GetPrice и два перехвата", // перехватчик видит имя метода и аргументы
    dpState.LastMethod == "GetPrice" && dpState.Intercepted == 2, // имя записано, перехватов два
    $"метод={dpState.LastMethod}, перехватов={dpState.Intercepted}"); // фактические значения

var classNote = "";                                     // что скажет DispatchProxy на класс
try
{
    _ = DispatchProxy.Create<VirtualCatalog, CachingDispatchProxy>(); // класс вместо интерфейса
    classNote = "прокси создан";                        // сюда не попадём
}
catch (ArgumentException ex)                            // ожидаем ArgumentException про интерфейс
{
    classNote = $"{ex.GetType().Name}: {ex.Message}";   // тип и текст исключения
}
Check("DispatchProxy: только интерфейс, класс — ArgumentException", // проверка на уровне API
    classNote.Contains("must be an interface"), classNote); // печатаем текст ошибки как есть

Console.WriteLine("== Castle DynamicProxy: интерфейсный прокси и классовый ==");

var castleReal = new RealPriceCatalog();                // реальный сервис под интерфейсным прокси
var interceptor = new CachingInterceptor();             // перехватчик с кэшем
var castleProxy = new ProxyGenerator()                  // ProxyGenerator из Castle.Core
    .CreateInterfaceProxyWithTarget<IPriceCatalog>(castleReal, interceptor); // прокси реализует интерфейс, target — реальный объект
Check("интерфейсный прокси: тип из рантайма, интерфейс тот же", // наружу снова IPriceCatalog
    castleProxy.GetType() != typeof(RealPriceCatalog) && castleProxy is IPriceCatalog, // тип другой, интерфейс сохранён
    castleProxy.GetType().Name);                        // фактическое имя сгенерированного типа

var castle1 = castleProxy.GetPrice("A-1");              // первый вызов: промах
var castle2 = castleProxy.GetPrice("A-1");              // второй вызов: попадание перехватчика
Check("интерфейсный прокси: кэш перехватчика, реальный вызван один раз", // IInvocation.Proceed вызывается один раз
    castle1 == 1990m && castle2 == 1990m && castleReal.Calls == 1 && interceptor.Intercepted == 2, // два перехвата, один вызов сервиса
    $"price={castle1}/{castle2} calls={castleReal.Calls} перехватов={interceptor.Intercepted}"); // фактические значения

var classInterceptor = new CachingInterceptor();        // отдельный перехватчик для классового прокси
var classCastle = new ProxyGenerator().CreateClassProxy<VirtualCatalog>(classInterceptor); // прокси наследует класс
var castleVirt = classCastle.GetPrice("A-1");           // virtual-метод перехвачен и вызван реальный
var castleNonVirt = classCastle.NonVirtual(21);         // не-virtual метод перехватчика не видит
Check("класс: virtual перехвачен, не-virtual — нет",    // как и у DispatchProxy, переопределяемы только virtual
    castleVirt == 1990m && castleNonVirt == 42 && classCastle.Calls == 1 && classInterceptor.Intercepted == 1, // один перехват, реальный вызван
    $"virtual={castleVirt} nonvirtual={castleNonVirt} calls={classCastle.Calls} перехватов={classInterceptor.Intercepted}"); // фактические значения

var sealedCastleFailed = false;                         // флаг: создание прокси упало
var sealedCastleNote = "";                              // что именно произошло
try
{
    _ = new ProxyGenerator().CreateClassProxy<RealPriceCatalog>(new CachingInterceptor()); // sealed класс проксировать нельзя
    sealedCastleNote = "прокси создан";                 // сюда попадём, только если это возможно
}
catch (Exception ex)                                    // ожидаем ошибку
{
    sealedCastleFailed = true;                          // запоминаем факт отказа
    sealedCastleNote = $"{ex.GetType().Name}: {ex.Message}"; // тип и текст исключения
}
Check("sealed-класс: Castle не может создать классовый прокси", // наследника sealed-класса не бывает
    sealedCastleFailed, sealedCastleNote);              // печатаем текст ошибки как есть

Console.WriteLine("== EF Core Lazy Loading Proxies: навигация грузится по обращению ==");

var lazyOptions = new DbContextOptionsBuilder<LibraryDb>() // настройки контекста с прокси
    .UseSqlite("Data Source=data/proxy.db")             // файл SQLite в папке стенда
    .UseLazyLoadingProxies()                            // EF создаёт прокси-наследников сущностей
    .Options;                                           // готовые опции
using (var setup = new LibraryDb(lazyOptions))          // контекст для наполнения базы
{
    setup.Database.EnsureDeleted();                     // чистая база каждый прогон
    setup.Database.EnsureCreated();                     // создаём таблицы
    setup.Authors.Add(new Author                        // автор с двумя книгами
    {
        Name = "Лев Толстой",                          // имя автора
        Books = { new Book { Title = "Война и мир" }, new Book { Title = "Анна Каренина" } } // навигация заполнена
    });
    setup.SaveChanges();                                // пишем в базу
}
using (var db = new LibraryDb(lazyOptions))             // новый контекст: в памяти ничего не закэшировано
{
    var author = db.Authors.Find(1)!;                   // Find — без Include, навигации не загружены
    var typeName = author.GetType().Name;               // фактический тип сущности
    var books = author.Books.Count;                     // обращение к навигации — прокси делает запрос
    Check("прокси-тип сущности и ленивая загрузка",     // EF вернул прокси, а не Author
        typeName != "Author" && books == 2,             // тип подменён, книг две
        $"тип={typeName} books={books}");               // фактические значения
}
var plainOptions = new DbContextOptionsBuilder<LibraryDb>().UseSqlite("Data Source=data/proxy.db").Options; // тот же файл без прокси
using (var db = new LibraryDb(plainOptions))            // контекст без UseLazyLoadingProxies
{
    var author = db.Authors.Find(1)!;                   // тот же Find
    Check("без UseLazyLoadingProxies: тип Author, навигация пустая", // ленивая загрузка выключена
        author.GetType().Name == "Author" && author.Books.Count == 0, // настоящий Author и ноль книг
        $"тип={author.GetType().Name} books={author.Books.Count}"); // фактические значения
}

Console.WriteLine("== цена прокси: аллокации и время на 200 000 вызовов ==");

const int N = 200_000;                                  // число вызовов в каждом замере
double MeasureMs(Func<decimal> call, out long bytes)    // локальная функция: время и байты на N вызовов
{
    for (var i = 0; i < 1_000; i++) call();             // прогрев: JIT и первые записи кэша
    var sw = new Stopwatch();                           // часы создаём до замера байтов, чтобы не попали в счёт
    var before = GC.GetAllocatedBytesForCurrentThread(); // выделено байт до замера
    sw.Start();                                         // запускаем часы
    for (var i = 0; i < N; i++) call();                 // N вызовов подряд
    sw.Stop();                                          // останавливаем часы
    bytes = GC.GetAllocatedBytesForCurrentThread() - before; // выделено байт за замер
    return sw.Elapsed.TotalMilliseconds;                // миллисекунды на N вызовов
}

IPriceCatalog direct = new RealPriceCatalog();          // прямой вызов через интерфейс
IPriceCatalog cacheProxy = new CachingPriceProxy(new RealPriceCatalog(), () => DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1)); // свой кэш-прокси
IPriceCatalog dispatchProxy = CachingDispatchProxy.Wrap(new RealPriceCatalog()); // DispatchProxy с тем же перехватчиком
IPriceCatalog castleProxy2 = new ProxyGenerator()       // Castle без кэша: чистая цена перехвата
    .CreateInterfaceProxyWithTarget<IPriceCatalog>(new RealPriceCatalog(), new PassThroughInterceptor()); // сквозной перехватчик

var directMs = MeasureMs(() => direct.GetPrice("A-1"), out var directBytes); // прямой вызов
var cacheMs = MeasureMs(() => cacheProxy.GetPrice("A-1"), out var cacheBytes); // свой кэш-прокси
var dispatchMs = MeasureMs(() => dispatchProxy.GetPrice("A-1"), out var dispatchBytes); // DispatchProxy
var castleMs = MeasureMs(() => castleProxy2.GetPrice("A-1"), out var castleBytes); // Castle DynamicProxy

Check("прямой вызов через интерфейс не аллоцирует",    // боксинга и объектов на вызов нет
    directBytes == 0,                                   // ноль байт за 200 000 вызовов
    $"{directMs:F1} мс, {directBytes} Б");              // фактические миллисекунды и байты
Check("свой кэш-прокси добавляет время, но не аллоцирует", // словарь и часы — без новых объектов
    cacheMs > directMs && cacheBytes == 0,              // медленнее прямого, но ноль байт
    $"{cacheMs:F1} мс против {directMs:F1} мс, {cacheBytes} Б"); // фактические значения
Check("DispatchProxy аллоцирует на каждом вызове",      // массив args и бокс decimal в Invoke
    dispatchBytes > 0,                                  // байты есть
    $"{dispatchMs:F1} мс, {dispatchBytes} Б, {dispatchBytes / N} Б/вызов"); // фактические значения
Check("Castle-прокси медленнее прямого вызова",         // перехват и IInvocation стоят денег
    castleMs > directMs,                                // медленнее без кэша
    $"{castleMs:F1} мс против {directMs:F1} мс, {castleBytes} Б"); // фактические значения

Console.WriteLine();
Console.WriteLine($"итог: {total - fail} из {total} проверок сошлись"); // итоговая строка стенда
return fail == 0 ? 0 : 1;                               // код возврата: 1, если есть расхождения

// ==== типы стенда ====

public interface IPriceCatalog                                  // интерфейс каталога цен: его видят и прокси, и декоратор
{
    decimal GetPrice(string sku);                               // единственный метод — цена по артикулу
}

public sealed class RealPriceCatalog : IPriceCatalog            // настоящий сервис: его вызовы считаем
{
    public int Calls { get; private set; }                      // сколько раз реально вызывали GetPrice
    public decimal GetPrice(string sku)                         // реальная работа: в проде — запрос в базу
    {
        Calls++;                                                // фиксируем вызов
        return sku == "A-1" ? 1990m : 350m;                     // две цены для проверок
    }
}

public sealed class CachingPriceProxy : IPriceCatalog           // кэширующий прокси: тот же интерфейс, что у реального
{
    private readonly IPriceCatalog _inner;                      // обёрнутый реальный сервис
    private readonly Func<DateTimeOffset> _clock;               // часы: в проверках управляемые
    private readonly TimeSpan _ttl;                             // срок жизни записи кэша
    private readonly Dictionary<string, (decimal Price, DateTimeOffset Expires)> _cache = new(); // кэш «артикул → цена и срок»
    public int Hits { get; private set; }                       // сколько раз ответ взят из кэша

    public CachingPriceProxy(IPriceCatalog inner, Func<DateTimeOffset> clock, TimeSpan ttl) // всё приходит снаружи
    {
        _inner = inner;                                         // реальный сервис
        _clock = clock;                                         // источник времени
        _ttl = ttl;                                             // TTL записей
    }

    public decimal GetPrice(string sku)                         // решение «вызвать реальный или отдать из кэша»
    {
        if (_cache.TryGetValue(sku, out var entry) && entry.Expires > _clock()) // запись есть и не протухла
        {
            Hits++;                                             // попадание
            return entry.Price;                                 // реальный сервис не вызывается
        }
        var price = _inner.GetPrice(sku);                       // промах: единственный вызов реального
        _cache[sku] = (price, _clock() + _ttl);                 // запоминаем цену и срок
        return price;                                           // отдаём цену вызывающему
    }
}

public sealed class ProtectionPriceProxy : IPriceCatalog        // защитный прокси: проверяет право до вызова
{
    private readonly IPriceCatalog _inner;                      // реальный сервис
    private readonly string _role;                              // роль того, от чьего имени идёт вызов

    public ProtectionPriceProxy(IPriceCatalog inner, string role) // сервис и роль — снаружи
    {
        _inner = inner;                                         // запоминаем сервис
        _role = role;                                           // запоминаем роль
    }

    public decimal GetPrice(string sku)                         // сначала права, потом реальный вызов
    {
        if (_role != "admin")                                   // не администратор — отказ
            throw new UnauthorizedAccessException($"роль {_role} не имеет доступа к ценам"); // исключение до вызова
        return _inner.GetPrice(sku);                            // разрешённому — обычный вызов
    }
}

public sealed class LazyPriceProxy : IPriceCatalog              // ленивый прокси: реальный объект создаётся по требованию
{
    private readonly Func<IPriceCatalog> _factory;              // как создать реальный объект
    private IPriceCatalog? _inner;                              // созданный объект; до первого вызова — null
    public IPriceCatalog? Real => _inner;                       // видно в проверках: объекта ещё нет

    public LazyPriceProxy(Func<IPriceCatalog> factory) => _factory = factory; // фабрика приходит снаружи

    public decimal GetPrice(string sku)                         // при первом обращении создаём реальный
    {
        _inner ??= _factory();                                  // создаётся ровно один раз
        return _inner.GetPrice(sku);                            // дальше — вызов реального
    }
}

public sealed class LoggingDecorator : IPriceCatalog            // декоратор того же интерфейса — для контраста
{
    private readonly IPriceCatalog _inner;                      // реальный сервис
    private readonly List<string> _log;                         // журнал вызовов
    public LoggingDecorator(IPriceCatalog inner, List<string> log) // сервис и журнал — снаружи
    {
        _inner = inner;                                         // запоминаем сервис
        _log = log;                                             // запоминаем журнал
    }

    public decimal GetPrice(string sku)                         // декоратор не выбирает «вызвать или нет»
    {
        _log.Add($"log:{sku}");                                 // своё поведение до вызова
        return _inner.GetPrice(sku);                            // и всегда делегирует дальше
    }
}

public class CachingDispatchProxy : DispatchProxy        // перехватчик DispatchProxy: тип-прокси генерируется в рантайме
{
    private readonly Dictionary<string, decimal> _cache = new(); // кэш ответов по артикулу
    private IPriceCatalog? _inner;                       // реальный сервис (задаётся после Create)
    public int Intercepted { get; private set; }         // сколько вызовов перехвачено
    public string? LastMethod { get; private set; }      // имя последнего перехваченного метода

    public static IPriceCatalog Wrap(IPriceCatalog inner) // собирает прокси и кладёт внутрь реальный сервис
    {
        var proxy = Create<IPriceCatalog, CachingDispatchProxy>(); // возвращает сгенерированного наследника
        ((CachingDispatchProxy)(object)proxy)._inner = inner; // у наследника видны поля базового типа
        return proxy;                                    // наружу — IPriceCatalog
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) // сюда попадает каждый вызов метода интерфейса
    {
        Intercepted++;                                   // считаем перехват
        LastMethod = targetMethod?.Name;                 // запоминаем имя метода
        var sku = (string)args![0]!;                     // единственный аргумент GetPrice — артикул
        if (_cache.TryGetValue(sku, out var cached))     // есть в кэше?
            return cached;                               // попадание: реальный вызывать не надо
        var result = (decimal)targetMethod!.Invoke(_inner!, args)!; // промах: вызываем реальный через рефлексию
        _cache[sku] = result;                            // запоминаем ответ
        return result;                                   // и возвращаем
    }
}

public class VirtualCatalog : IPriceCatalog              // класс для классовых прокси: virtual можно перехватить
{
    public int Calls { get; private set; }               // сколько раз вызывался реальный метод
    public virtual decimal GetPrice(string sku)          // virtual: переопределяется прокси
    {
        Calls++;                                         // фиксируем вызов
        return sku == "A-1" ? 1990m : 350m;              // те же две цены
    }

    public decimal NonVirtual(int x) => x * 2;           // не virtual: перехват невозможен
}

public class CachingInterceptor : IInterceptor           // перехватчик Castle: решает, вызывать ли Proceed
{
    private readonly Dictionary<string, decimal> _cache = new(); // кэш ответов по артикулу
    public int Intercepted { get; private set; }         // сколько вызовов перехвачено

    public void Intercept(IInvocation invocation)        // Castle вызывает это на каждый перехваченный метод
    {
        Intercepted++;                                   // считаем перехват
        if (invocation.Method.Name == "GetPrice" && invocation.Arguments.Length == 1) // только наш метод с одним аргументом
        {
            var sku = (string)invocation.Arguments[0]!;  // артикул из аргументов
            if (_cache.TryGetValue(sku, out var cached)) // есть в кэше?
            {
                invocation.ReturnValue = cached;         // попадание: реальный метод не вызываем
                return;                                  // Intercept завершён
            }
            invocation.Proceed();                        // промах: вызываем реальный метод
            _cache[sku] = (decimal)invocation.ReturnValue!; // запоминаем результат
            return;                                      // готово
        }
        invocation.Proceed();                            // любой другой метод — просто дальше
    }
}

public class PassThroughInterceptor : IInterceptor       // сквозной перехватчик: чистая цена перехвата Castle
{
    public void Intercept(IInvocation invocation) => invocation.Proceed(); // просто вызывает реальный метод
}

public class Author                                      // сущность EF: не sealed и virtual-навигация — требование прокси
{
    public int Id { get; set; }                          // первичный ключ
    public string Name { get; set; } = "";               // имя автора
    public virtual List<Book> Books { get; set; } = new(); // virtual: прокси переопределяет свойство и догружает книги
}

public class Book                                        // вторая сущность
{
    public int Id { get; set; }                          // первичный ключ
    public string Title { get; set; } = "";              // название книги
    public int AuthorId { get; set; }                    // внешний ключ на автора
    public virtual Author Author { get; set; } = null!;  // обратная навигация тоже virtual
}

public class LibraryDb : DbContext                       // контекст: таблицы авторов и книг
{
    public LibraryDb(DbContextOptions<LibraryDb> options) : base(options) { } // опции приходят извне
    public DbSet<Author> Authors => Set<Author>();       // набор авторов
}







