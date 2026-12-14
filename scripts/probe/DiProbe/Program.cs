// Стенд главы «Dependency Injection»: что реально делают времена жизни, как контейнер
// ловит captive dependency, что добавляют Scrutor (скан и декораторы) и Autofac.
// Каждая проверка печатает "ok | что проверяли | что получилось"; расхождение меняет код возврата.
using Autofac;                                          // Autofac: RegisterAssemblyTypes, RegisterDecorator, BeginLifetimeScope
using Autofac.Extensions.DependencyInjection;           // AutofacServiceProvider — мост Autofac в стандартный IServiceProvider
using Microsoft.Extensions.DependencyInjection;         // ServiceCollection, BuildServiceProvider, CreateScope, времена жизни
using Scrutor;                                          // Scan() и Decorate() — расширения поверх стандартного контейнера

var fail = 0;                                           // сколько проверок не сошлось
var total = 0;                                          // сколько проверок всего
void Check(string name, bool ok, string got)            // единый формат вывода любой проверки
{
    total++;                                            // ещё одна проверка
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} | {name} | {got}"); // печатаем результат строкой
    if (!ok) fail++;                                    // расхождение попадёт в код возврата
}

// Провайдер собирается из лямбды: так видно, что регистрации — это данные, а не атрибуты класса.
static ServiceProvider Build(Action<IServiceCollection> configure, bool validateScopes = false, bool validateOnBuild = false)
{
    var services = new ServiceCollection();             // пустой контейнер стандартного Microsoft DI
    configure(services);                                // тестовая конфигурация регистраций
    return services.BuildServiceProvider(new ServiceProviderOptions // сборка провайдера с проверками
    {
        ValidateScopes = validateScopes,                // ловит «singleton съел scoped» и resolve scoped из корня
        ValidateOnBuild = validateOnBuild               // ловит неразрешимые зависимости ещё при старте
    });
}

Console.WriteLine("== времена жизни: transient, scoped, singleton ==");

using (var provider = Build(s => s.AddTransient<Leaf>()))          // transient: новый экземпляр на каждый resolve
using (var scope = provider.CreateScope())                          // scope есть, но transient от него не зависит
{
    var first = scope.ServiceProvider.GetRequiredService<Leaf>();   // первый resolve
    var second = scope.ServiceProvider.GetRequiredService<Leaf>();  // второй resolve в том же scope
    Check("transient: два resolve в одном scope дают разные экземпляры", // ожидаем разные объекты
        !ReferenceEquals(first, second),                            // сравниваем ссылки
        string.Join(" vs ", first.Short, second.Short));            // печатаем оба идентификатора
}

using (var provider = Build(s => s.AddScoped<Leaf>()))              // scoped: один экземпляр на scope
{
    using var scopeA = provider.CreateScope();                      // первый scope (условно — первый запрос)
    using var scopeB = provider.CreateScope();                      // второй scope (второй запрос)
    var a1 = scopeA.ServiceProvider.GetRequiredService<Leaf>();     // resolve внутри первого scope
    var a2 = scopeA.ServiceProvider.GetRequiredService<Leaf>();     // повторный resolve внутри того же scope
    var b1 = scopeB.ServiceProvider.GetRequiredService<Leaf>();     // resolve во втором scope
    Check("scoped: внутри scope экземпляр один",                    // ожидаем тот же объект
        ReferenceEquals(a1, a2),                                    // сравниваем ссылки внутри scope
        string.Join(" = ", a1.Short, a2.Short));                    // оба идентификатора должны совпасть
    Check("scoped: в разных scope экземпляры разные",                // ожидаем разные объекты
        !ReferenceEquals(a1, b1),                                   // сравниваем ссылки между scope
        string.Join(" vs ", a1.Short, b1.Short));                   // печатаем оба идентификатора
}

using (var provider = Build(s => s.AddSingleton<Leaf>()))           // singleton: один экземпляр на процесс
{
    using var scopeA = provider.CreateScope();                      // первый scope
    using var scopeB = provider.CreateScope();                      // второй scope
    var a = scopeA.ServiceProvider.GetRequiredService<Leaf>();      // resolve в первом scope
    var b = scopeB.ServiceProvider.GetRequiredService<Leaf>();      // resolve во втором scope
    Check("singleton: один экземпляр на все scope",                 // ожидаем тот же объект
        ReferenceEquals(a, b),                                      // сравниваем ссылки между scope
        string.Join(" = ", a.Short, b.Short));                      // идентификаторы совпадают
}

Console.WriteLine("\n== captive dependency: singleton, который съел scoped ==");

using (var provider = Build(s =>                                    // включён ValidateScopes — как в Development
{
    s.AddScoped<Leaf>();                                            // «запросная» зависимость
    s.AddSingleton<Warmup>();                                       // singleton, которому она нужна
}, validateScopes: true))
{
    string message;                                                 // сюда попадёт текст исключения
    try
    {
        using var scope = provider.CreateScope();                   // открываем scope, как это делает запрос
        scope.ServiceProvider.GetRequiredService<Warmup>();         // пытаемся получить singleton
        message = "(исключения нет)";                               // сюда мы попасть не должны
    }
    catch (InvalidOperationException ex)                            // контейнер обязан отказать
    {
        message = ex.Message;                                       // печатаем дословный текст ошибки
    }
    Check("ValidateScopes=true: singleton со scoped-зависимостью не собирается", // ожидаем отказ
        message.Contains("Cannot consume scoped service"),           // ключевая часть сообщения
        message);                                                   // полный текст ошибки
}

using (var provider = Build(s =>                                    // тот же граф, но без проверок — «как в Production»
{
    s.AddScoped<Leaf>();                                            // «запросная» зависимость
    s.AddSingleton<Warmup>();                                       // singleton, которому она нужна
}))
{
    Leaf captured;                                                  // экземпляр, который singleton заберёт себе
    using (var scope = provider.CreateScope())                      // первый «запрос»
    {
        captured = scope.ServiceProvider.GetRequiredService<Warmup>().Leaf; // singleton создаётся здесь
    }
    using (var scope = provider.CreateScope())                      // второй «запрос»
    {
        var same = scope.ServiceProvider.GetRequiredService<Warmup>().Leaf; // singleton отдаёт свою зависимость
        Check("без проверок singleton держит один scoped-экземпляр на все запросы", // это и есть captive dependency
            ReferenceEquals(captured, same),                        // ссылки совпадают
            string.Join(" = ", captured.Short, same.Short));        // идентификаторы совпадают
        Check("такой экземпляр не освобождается при закрытии scope", // утечка: Dispose не вызван
            !same.Disposed,                                         // флаг Dispose остался false
            $"Disposed={same.Disposed}");                            // печатаем фактическое значение
    }

    provider.Dispose();                                             // останавливаем «приложение»
    Check("scoped-экземпляр освобождается только вместе с корневым провайдером", // один Dispose на весь процесс
        captured.Disposed,                                          // после Dispose провайдера флаг станет true
        $"Disposed={captured.Disposed}");                            // печатаем фактическое значение
}

using (var provider = Build(s => s.AddScoped<Leaf>(), validateScopes: true)) // проверки включены
{
    string message;                                                 // текст исключения при resolve из корня
    try
    {
        provider.GetRequiredService<Leaf>();                        // корневой провайдер — это не scope запроса
        message = "(исключения нет)";                               // сюда попасть не должны
    }
    catch (InvalidOperationException ex)                            // ожидаем отказ контейнера
    {
        message = ex.Message;                                       // дословный текст ошибки
    }
    Check("ValidateScopes=true: resolve scoped из корня запрещён",   // иначе получили бы «долгоживущий» экземпляр
        message.Contains("Cannot resolve scoped service"),           // ключевая часть сообщения
        message);                                                   // полный текст ошибки
}

{
    string message;                                                 // текст исключения при сборке провайдера
    try
    {
        using var provider = Build(s => s.AddSingleton<Broken>(), validateOnBuild: true); // неразрешимая зависимость
        message = "(исключения нет)";                               // сюда попасть не должны
    }
    catch (Exception ex)                                            // ожидаем падение на старте, а не в рантайме
    {
        message = $"{ex.GetType().Name}: {ex.Message}";              // тип и текст исключения
    }
    Check("ValidateOnBuild=true: ошибка регистрации видна при старте", // не в первом запросе пользователя
        message.Contains("Unable to resolve service"),               // ключевая часть сообщения
        message);                                                   // полный текст ошибки
}


Console.WriteLine("\n== Scrutor: скан сборки вместо ручных регистраций ==");

using (var provider = Build(s => s.Scan(scan =>                     // Scan — API Scrutor поверх IServiceCollection
    scan.FromAssemblyOf<IPricingStrategy>()                         // берём сборку стенда
        .AddClasses(c => c.AssignableTo<IPricingStrategy>())        // все классы, реализующие контракт
        .AsImplementedInterfaces()                                  // регистрируем их под интерфейсом
        .WithScopedLifetime())))                                    // время жизни scoped
using (var scope = provider.CreateScope())                          // все проверки — внутри scope
{
    var found = scope.ServiceProvider.GetServices<IPricingStrategy>().ToList(); // все регистрации контракта
    Check("Scrutor: скан собрал все реализации из сборки",          // ждём три стратегии
        found.Count == 3,                                           // ровно три класса
        string.Join(", ", found.Select(f => f.Kind)));              // печатаем их ключи
    var single = scope.ServiceProvider.GetRequiredService<IPricingStrategy>(); // resolve одного (без IEnumerable)
    Check("Scrutor: одиночный resolve отдаёт последнюю регистрацию", // порядок регистрации = порядок скана
        single.GetType() == found[^1].GetType(),                    // последний в списке и есть одиночный
        single.GetType().Name);                                     // печатаем имя типа
    var byKey = found.ToDictionary(f => f.Kind, f => f);            // словарь «ключ → стратегия» вместо keyed services
    Check("Scrutor: выбор по ключу — словарь из IEnumerable",       // так делают, когда ключ приходит из данных
        byKey["card"].GetType().Name == "CardStrategy",             // достаём стратегию по ключу
        string.Join(", ", byKey.Keys));                             // печатаем все ключи
    string missing;                                                 // текст исключения для неизвестного ключа
    try
    {
        _ = byKey["crypto"];                                        // ключа в словаре нет
        missing = "(исключения нет)";                               // сюда попасть не должны
    }
    catch (KeyNotFoundException ex)                                 // ожидаем KeyNotFoundException
    {
        missing = ex.GetType().Name;                                // запоминаем тип исключения
    }
    Check("Scrutor: неизвестный ключ падает явно",                  // лучше 500 с понятной причиной, чем null
        missing == "KeyNotFoundException",                          // проверяем тип
        missing);                                                   // печатаем тип исключения
}

Console.WriteLine("\n== стратегия через keyed services: ключ вместо switch ==");

using (var provider = Build(s =>                                          // .NET 8: ключи встроены в контейнер
{
    s.AddKeyedScoped<IPricingStrategy, CardStrategy>("card");             // ключ "card" → CardStrategy
    s.AddKeyedScoped<IPricingStrategy, CashStrategy>("cash");             // ключ "cash" → CashStrategy
    s.AddTransient<KeyedCheckout>();                                      // потребитель со [FromKeyedServices]
}))
using (var scope = provider.CreateScope())                                 // как в одном HTTP-запросе
{
    var byCard = scope.ServiceProvider.GetRequiredKeyedService<IPricingStrategy>("card"); // выбор по ключу
    Check("keyed: ключ выбирает реализацию",                               // без switch в бизнес-коде
        byCard is CardStrategy,                                           // ожидаем карточную стратегию
        byCard.GetType().Name);                                           // печатаем имя типа
    var checkout = scope.ServiceProvider.GetRequiredService<KeyedCheckout>(); // атрибут стоит в конструкторе
    Check("[FromKeyedServices]: параметр получает стратегию по ключу",     // ключ зашит в конструкторе
        checkout.Strategy is CardStrategy,                                // контейнер подставил нужную
        checkout.Strategy.GetType().Name);                                // печатаем имя типа
    string missing;                                                       // текст исключения
    try
    {
        _ = scope.ServiceProvider.GetRequiredKeyedService<IPricingStrategy>("crypto"); // такого ключа нет
        missing = "(исключения нет)";                                     // сюда попасть не должны
    }
    catch (InvalidOperationException ex)                                  // контейнер обязан отказать
    {
        missing = ex.GetType().Name;                                      // запоминаем тип исключения
    }
    Check("keyed: неизвестный ключ падает явно",                          // не null, а исключение
        missing == "InvalidOperationException",                           // проверяем тип
        missing);                                                         // печатаем тип исключения
}

Console.WriteLine("\n== стратегия руками: две регистрации без ключей ==");

using (var provider = Build(s =>                                          // самый частый «ручной» вариант
{
    s.AddScoped<IPricingStrategy, CardStrategy>();                        // первая реализация
    s.AddScoped<IPricingStrategy, CashStrategy>();                        // вторая — «перекрывает» первую
}))
using (var scope = provider.CreateScope())                                 // как в одном запросе
{
    var single = scope.ServiceProvider.GetRequiredService<IPricingStrategy>(); // resolve без ключа
    Check("руками: одиночный resolve молча отдаёт последнюю регистрацию",   // никакой ошибки не будет
        single is CashStrategy,                                           // получили вторую реализацию
        single.GetType().Name);                                           // печатаем имя типа
    var all = scope.ServiceProvider.GetServices<IPricingStrategy>().ToList(); // все регистрации
    Check("руками: обе реализации видны только через IEnumerable",        // по одной их не различить
        all.Count == 2,                                                   // контейнер хранит обе
        all.Count.ToString());                                            // печатаем количество
}

Console.WriteLine("\n== Scrutor: Decorate вместо ручной обёртки ==");

using (var provider = Build(s =>
{
    s.AddScoped<IPriceCalculator, EfPriceCalculator>();             // базовая регистрация: «настоящий» расчёт
    s.Decorate<IPriceCalculator, CachedPriceCalculator>();          // первый Decorate — ближе к базе (внутри)
    s.Decorate<IPriceCalculator, LoggingPriceCalculator>();         // второй Decorate — снаружи
}))
using (var scope = provider.CreateScope())                          // декораторы и база — в одном scope
{
    var calculator = scope.ServiceProvider.GetRequiredService<IPriceCalculator>(); // получаем всю цепочку
    Check("Decorate: снаружи оказывается последний декоратор",      // порядок Decorate = порядок вызовов
        calculator is LoggingPriceCalculator,                       // внешний тип — Logging
        calculator.GetType().Name);                                 // печатаем имя типа
    Trace.Clear();                                                  // чистим журнал вызовов
    var first = calculator.Price("sku-1");                          // первый вызов: всё мимо кэша
    Check("Decorate: первый вызов проходит всю цепочку",            // log → cache miss → ef
        Trace.Text == "log:begin > cache:miss > ef > log:end",  // ожидаемая последовательность
        Trace.Text);                                 // фактическая последовательность
    Trace.Clear();                                                  // чистим журнал вызовов
    var second = calculator.Price("sku-1");                         // второй вызов по тому же ключу
    Check("Decorate: второй вызов берёт значение из кэша",          // log → cache hit, без ef
        Trace.Text == "log:begin > cache:hit > log:end",        // ожидаемая последовательность
        Trace.Text);                                 // фактическая последовательность
    Check("Decorate: оба вызова вернули одно значение",             // декоратор не поменял результат
        first == second,                                            // сравниваем значения
        $"{first} == {second}");                                    // печатаем оба значения
}


Console.WriteLine("\n== Autofac: те же задачи другим контейнером ==");

void ConfigureAutofac(ContainerBuilder cb)                              // один конфигуратор для контейнера и моста
{
    cb.RegisterType<Leaf>().InstancePerLifetimeScope();                 // scoped-аналог: экземпляр на lifetime scope
    cb.RegisterType<Warmup>().SingleInstance();                         // singleton-аналог
    cb.RegisterType<EfPriceCalculator>().As<IPriceCalculator>().InstancePerLifetimeScope(); // базовая регистрация
    cb.RegisterDecorator<LoggingPriceCalculator, IPriceCalculator>();   // декоратор описывается отдельной строкой
    cb.RegisterAssemblyTypes(typeof(IPricingStrategy).Assembly)         // скан сборки вместо ручных регистраций
        .AssignableTo<IPricingStrategy>()                               // все реализации контракта
        .AsImplementedInterfaces()                                      // регистрируем под интерфейсом
        .InstancePerLifetimeScope();                                    // время жизни как у scoped
}

var builder = new ContainerBuilder();                                  // сборщик Autofac
ConfigureAutofac(builder);                                             // те же регистрации, что уйдут в мост
using var container = builder.Build();                                  // контейнер готов

using (var scope = container.BeginLifetimeScope())                      // lifetime scope — аналог CreateScope
{
    var calculator = scope.Resolve<IPriceCalculator>();                  // получаем цепочку из контейнера
    Check("Autofac: RegisterDecorator надевает декоратор",               // декоратор не надо писать руками
        calculator is LoggingPriceCalculator,                            // внешний тип — Logging
        calculator.GetType().Name);                                      // печатаем имя типа
    var strategies = scope.Resolve<IEnumerable<IPricingStrategy>>().ToList(); // Autofac отдаёт все регистрации
    Check("Autofac: скан сборки нашёл те же реализации",                 // тот же результат, что у Scrutor
        strategies.Count == 3,                                           // ровно три стратегии
        strategies.Count.ToString());                                    // печатаем количество
}

using (var scopeA = container.BeginLifetimeScope())                     // первый scope
using (var scopeB = container.BeginLifetimeScope())                     // второй scope
{
    var a1 = scopeA.Resolve<Leaf>();                                     // resolve в первом scope
    var a2 = scopeA.Resolve<Leaf>();                                     // повторный resolve в том же scope
    var b1 = scopeB.Resolve<Leaf>();                                     // resolve во втором scope
    Check("Autofac: InstancePerLifetimeScope — один экземпляр на scope", // то же поведение, что у scoped
        ReferenceEquals(a1, a2) && !ReferenceEquals(a1, b1),             // внутри совпадает, между scope — нет
        $"{a1.Short} = {a2.Short}, {a1.Short} vs {b1.Short}");           // печатаем идентификаторы
}

using (var scopeA = container.BeginLifetimeScope())                     // первый scope
using (var scopeB = container.BeginLifetimeScope())                     // второй scope
{
    var first = scopeA.Resolve<Warmup>().Leaf;                           // singleton создаётся в первом scope
    var second = scopeB.Resolve<Warmup>().Leaf;                          // второй scope получает его же зависимость
    Check("Autofac: captive dependency не ловится автоматически",        // SingleInstance забирает зависимость из корня
        ReferenceEquals(first, second),                                  // ссылки совпадают
        string.Join(" = ", first.Short, second.Short));                   // печатаем идентификаторы
}

Console.WriteLine("\n== фабрика: чего контейнер не умеет сам ==");

using (var provider = Build(s => s.AddTransient<Leaf>()))                  // transient-зависимость
{
    string message;                                                       // текст исключения
    try
    {
        _ = provider.GetRequiredService<Func<Leaf>>();                    // просим делегат-фабрику
        message = "(исключения нет)";                                     // сюда попасть не должны
    }
    catch (InvalidOperationException ex)                                  // Microsoft DI фабрику не выводит
    {
        message = ex.GetType().Name;                                      // запоминаем тип исключения
    }
    Check("Microsoft DI: Func<T> не резолвится без регистрации",          // делегат регистрируют руками
        message == "InvalidOperationException",                           // проверяем тип
        message);                                                         // печатаем тип
}

using (var provider = Build(s => s.AddScoped<Leaf>()))                     // scoped-зависимость
{
    var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>(); // доступна из корня всегда
    Leaf first, second;                                                   // экземпляры из двух scope
    using (var scope = scopeFactory.CreateScope())                        // «свой» scope на единицу работы
        first = scope.ServiceProvider.GetRequiredService<Leaf>();         // экземпляр №1
    using (var scope = scopeFactory.CreateScope())                        // второй scope той же формы
        second = scope.ServiceProvider.GetRequiredService<Leaf>();        // экземпляр №2
    Check("IServiceScopeFactory: свой scope даёт свой scoped-экземпляр",  // так singleton работает со scoped
        !ReferenceEquals(first, second),                                  // экземпляры разные
        string.Join(" vs ", first.Short, second.Short));                  // печатаем идентификаторы
    Check("IServiceScopeFactory: закрытие scope освобождает зависимости", // Dispose вызывается на выходе
        first.Disposed && second.Disposed,                                // оба уже освобождены
        $"{first.Disposed}, {second.Disposed}");                          // печатаем флаги Dispose
}

var factoryBuilder = new ContainerBuilder();                              // отдельный сборщик Autofac
factoryBuilder.RegisterType<Leaf>().InstancePerLifetimeScope();           // scoped-аналог
using (var leafContainer = factoryBuilder.Build())                        // контейнер готов
using (var scope = leafContainer.BeginLifetimeScope())                    // lifetime scope
{
    var leafFactory = scope.Resolve<Func<Leaf>>();                        // Autofac выводит фабрику сам
    var a = leafFactory();                                                // первый вызов фабрики
    var b = leafFactory();                                                // второй вызов фабрики
    Check("Autofac: Func<T> резолвится без регистрации",                  // неявная связь (implicit relationship)
        ReferenceEquals(a, b),                                            // InstancePerLifetimeScope: один на scope
        $"{a.Short} = {b.Short}");                                        // печатаем идентификаторы
    var lazy = scope.Resolve<Lazy<Leaf>>();                               // ленивая зависимость
    var before = lazy.IsValueCreated;                                     // до обращения объект не создан
    _ = lazy.Value;                                                       // первое обращение создаёт объект
    Check("Autofac: Lazy<T> создаёт объект при первом обращении",         // отложенная инициализация
        !before && lazy.IsValueCreated,                                   // до — false, после — true
        $"before={before}, after={lazy.IsValueCreated}");                 // печатаем оба флага
}

var factory = new AutofacServiceProviderFactory(ConfigureAutofac);       // фабрика, которой пользуется Generic Host
using var bridge = (AutofacServiceProvider)factory.CreateServiceProvider( // мост: стандартный IServiceProvider
    factory.CreateBuilder(new ServiceCollection()));                     // CreateBuilder делает Populate (IServiceScopeFactory)
using (var scope = bridge.CreateScope())                                 // CreateScope — штатный API Microsoft
{
    var viaBridge = scope.ServiceProvider.GetRequiredService<IPriceCalculator>(); // код потребителя не знает про Autofac
    Check("Autofac: через IServiceProvider доступны те же регистрации",   // проверяем совместимость API
        viaBridge is LoggingPriceCalculator,                              // декоратор на месте
        viaBridge.GetType().Name);                                       // печатаем имя типа
}

Console.WriteLine($"\nвсего проверок: {total}, расхождений: {fail}");     // сводка по стенду
Environment.ExitCode = fail == 0 ? 0 : 1;                               // код возврата: 0 — всё сошлось

// Зависимость с идентификатором: по нему видно, тот же экземпляр или новый.
sealed class Leaf : IDisposable
{
    public Guid Id { get; } = Guid.NewGuid();             // уникален для каждого экземпляра
    public string Short => Id.ToString("N")[..6];          // короткая форма для печати
    public bool Disposed { get; private set; }             // контейнер выставит флаг, вызвав Dispose
    public void Dispose() => Disposed = true;              // scoped-экземпляры освобождает контейнер
}

// Singleton, которому нужна scoped-зависимость: классический captive dependency.
sealed class Warmup(Leaf leaf)
{
    public Leaf Leaf { get; } = leaf;                      // ссылка живёт столько же, сколько singleton
}

// Потребитель с неразрешимой зависимостью: нужен только для проверки ValidateOnBuild.
sealed class Broken(IMissing missing)
{
    public IMissing Missing { get; } = missing;            // тип IMissing никто не регистрирует
}

interface IMissing { }                                     // контракт без реализации

// Контракт стратегии цены: три реализации — для скана сборки.
interface IPricingStrategy
{
    string Kind { get; }                                   // ключ стратегии (card, cash, bonus)
}

sealed class CardStrategy : IPricingStrategy { public string Kind => "card"; }   // стратегия для карт
sealed class CashStrategy : IPricingStrategy { public string Kind => "cash"; }   // стратегия для наличных
sealed class BonusStrategy : IPricingStrategy { public string Kind => "bonus"; } // стратегия для бонусов

// Потребитель, которому стратегия нужна по конкретному ключу: ключ зашит атрибутом в конструкторе.
sealed class KeyedCheckout([FromKeyedServices("card")] IPricingStrategy strategy)
{
    public IPricingStrategy Strategy { get; } = strategy;   // контейнер подставил стратегию по ключу
}

// Журнал вызовов: по нему видно порядок слоёв в цепочке декораторов.
static class Trace
{
    private static readonly List<string> Lines = [];        // записи в порядке вызовов
    public static void Add(string line) => Lines.Add(line); // добавить запись
    public static void Clear() => Lines.Clear();            // очистить перед следующей проверкой
    public static string Text => string.Join(" > ", Lines); // вся цепочка одной строкой
}

// Контракт расчёта цены: базовая реализация и два декоратора.
interface IPriceCalculator
{
    decimal Price(string sku);                              // цена за единицу товара
}

// «Настоящий» расчёт: единственное место, где считается цена.
sealed class EfPriceCalculator : IPriceCalculator
{
    public decimal Price(string sku)                        // считает цену по артикулу
    {
        Trace.Add("ef");                                    // отмечаем обращение к «базе»
        return 1000m;                                       // в стенде цена фиксированная
    }
}

// Декоратор кэша: запоминает результат первого вызова.
sealed class CachedPriceCalculator(IPriceCalculator inner) : IPriceCalculator
{
    private readonly Dictionary<string, decimal> cache = []; // кэш «артикул → цена»
    public decimal Price(string sku)                        // сначала смотрит в кэш
    {
        if (cache.TryGetValue(sku, out var cached))         // значение уже считали
        {
            Trace.Add("cache:hit");                         // отмечаем попадание
            return cached;                                  // наружу отдаём закэшированное
        }
        Trace.Add("cache:miss");                            // промах: идём внутрь
        var value = inner.Price(sku);                       // вызов следующего слоя
        cache[sku] = value;                                 // запоминаем результат
        return value;                                       // возвращаем посчитанное
    }
}

// Декоратор логирования: пишет «до» и «после» и передаёт вызов дальше.
sealed class LoggingPriceCalculator(IPriceCalculator inner) : IPriceCalculator
{
    public decimal Price(string sku)                        // обёртка вокруг остальной цепочки
    {
        Trace.Add("log:begin");                             // запись до вызова
        var value = inner.Price(sku);                       // вызов следующего слоя
        Trace.Add("log:end");                               // запись после вызова
        return value;                                       // результат не меняем
    }
}


