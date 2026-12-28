// Стенд главы «Options»: чем IOptions отличается от IOptionsSnapshot и IOptionsMonitor,
// когда значение перечитывается и как опции валидируются (DataAnnotations, FluentValidation).
// Каждая проверка печатает "ok | что проверяли | что получилось"; расхождение меняет код возврата.
using System.ComponentModel.DataAnnotations;            // [Required], [Range], [Url] — атрибуты для ValidateDataAnnotations
using System.Diagnostics;                               // Stopwatch: время чтения опций
using FluentValidation;                                 // AbstractValidator<T> — правила валидации в коде
using Microsoft.Extensions.Configuration;               // ConfigurationBuilder, AddInMemoryCollection, Reload
using Microsoft.Extensions.DependencyInjection;         // ServiceCollection, BuildServiceProvider, CreateScope
using Microsoft.Extensions.Options;                     // IOptions, IOptionsSnapshot, IOptionsMonitor

var fail = 0;                                           // сколько проверок не сошлось
var total = 0;                                          // сколько проверок всего
void Check(string name, bool ok, string got)            // единый формат вывода любой проверки
{
    total++;                                            // ещё одна проверка
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} | {name} | {got}"); // печатаем результат строкой
    if (!ok) fail++;                                    // расхождение попадёт в код возврата
}

// Конфигурация в памяти: значения можно менять на ходу и вызывать Reload — как с appsettings.json.
static IConfigurationRoot NewConfig(int retryCount = 3) // фабрика конфигурации для каждой секции проверок
{
    return new ConfigurationBuilder()                   // стандартный построитель конфигурации
        .AddInMemoryCollection(new Dictionary<string, string?> // источник значений — словарь в памяти
        {
            ["Shop:TimeoutSeconds"] = "30",             // валидное значение таймаута
            ["Shop:RetryCount"] = retryCount.ToString(), // число повторов передаём параметром
            ["Shop:Endpoint"] = "https://api.example"   // адрес, который требует [Required] + [Url]
        })
        .Build();                                       // IConfigurationRoot умеет Reload
}

// Провайдер с опциями: конфигурация привязывается к классу ShopOptions.
static ServiceProvider NewProvider(IConfigurationRoot config, Action<OptionsBuilder<ShopOptions>>? tune = null, bool validateScopes = false)
{
    var services = new ServiceCollection();              // пустой контейнер
    var builder = services.AddOptions<ShopOptions>()     // регистрируем опции одного типа
        .Bind(config.GetSection("Shop"));                // Bind: значения секции попадают в свойства
    tune?.Invoke(builder);                               // дополнительные настройки (валидация) от теста
    return services.BuildServiceProvider(new ServiceProviderOptions // собираем провайдер
    {
        ValidateScopes = validateScopes                   // ловит «singleton съел scoped»
    });
}

Console.WriteLine("== IOptions: одно значение на всё приложение ==");

{
    var config = NewConfig();                            // конфигурация со значениями по умолчанию
    using var provider = NewProvider(config);            // провайдер без дополнительных настроек
    var first = provider.GetRequiredService<IOptions<ShopOptions>>();  // первый resolve
    var second = provider.GetRequiredService<IOptions<ShopOptions>>(); // второй resolve
    Check("IOptions: сам объект IOptions — синглтон",     // контейнер отдаёт один и тот же объект
        ReferenceEquals(first, second),                  // сравниваем ссылки
        $"RetryCount={first.Value.RetryCount}");         // заодно печатаем значение
    config["Shop:RetryCount"] = "5";                     // меняем значение в источнике конфигурации
    config.Reload();                                     // сообщаем конфигурации, что значения изменились
    Check("IOptions: после Reload значение не меняется", // IOptions кэширует Value навсегда
        first.Value.RetryCount == 3,                     // ожидаем старое значение
        $"было 3, стало {first.Value.RetryCount}");      // печатаем фактическое значение
}

Console.WriteLine("\n== IOptionsSnapshot: снимок на scope ==");

{
    var config = NewConfig();                             // снова исходные значения
    using var provider = NewProvider(config);             // провайдер с теми же опциями
    using var scope1 = provider.CreateScope();            // первый scope (условно — первый запрос)
    var snapshot1 = scope1.ServiceProvider.GetRequiredService<IOptionsSnapshot<ShopOptions>>(); // снимок первого scope
    var before = snapshot1.Value.RetryCount;              // первое обращение фиксирует значение в снимке
    config["Shop:RetryCount"] = "5";                      // меняем значение в конфигурации
    config.Reload();                                      // перечитываем источник
    Check("IOptionsSnapshot: внутри scope значение не меняется", // снимок уже зафиксирован
        snapshot1.Value.RetryCount == before && before == 3, // повторное чтение отдаёт старое значение
        $"до Reload {before}, после Reload {snapshot1.Value.RetryCount}"); // печатаем оба значения
    using var scope2 = provider.CreateScope();            // второй scope — уже после Reload
    var snapshot2 = scope2.ServiceProvider.GetRequiredService<IOptionsSnapshot<ShopOptions>>(); // снимок второго scope
    Check("IOptionsSnapshot: новый scope видит новое значение", // снимок делается заново
        snapshot2.Value.RetryCount == 5,                  // ждём новое значение
        $"RetryCount={snapshot2.Value.RetryCount}");      // печатаем фактическое значение
    Check("IOptionsSnapshot: объекты в разных scope разные", // каждый scope — свой экземпляр
        !ReferenceEquals(snapshot1, snapshot2),           // сравниваем ссылки
        snapshot1.GetType().Name);                        // тип у обоих одинаковый
}

Console.WriteLine("\n== IOptionsMonitor: живое значение и OnChange ==");

{
    var config = NewConfig();                             // исходные значения
    using var provider = NewProvider(config);             // провайдер с опциями
    var monitor = provider.GetRequiredService<IOptionsMonitor<ShopOptions>>(); // живой монитор значений
    var seen = new List<int>();                           // сюда попадут уведомления OnChange
    var before = monitor.CurrentValue.RetryCount;         // стартовое значение до изменения источника
    Console.WriteLine($"стартовое значение: {before}");   // 3 — чтобы переход «было → стало» был виден
    using var subscription = monitor.OnChange(value => seen.Add(value.RetryCount)); // подписка на изменения
    config["Shop:RetryCount"] = "7";                      // меняем значение
    config.Reload();                                      // перечитываем источник
    Check("IOptionsMonitor: CurrentValue сразу новое",    // значение читается при каждом обращении
        before == 3 && monitor.CurrentValue.RetryCount == 7, // стартовое 3, после Reload новое 7
        $"было {before}, стало {monitor.CurrentValue.RetryCount}"); // печатаем оба значения
    Check("IOptionsMonitor: OnChange вызвался один раз",  // уведомление о смене значения
        seen.Count == 1 && seen[0] == 7,                  // одно уведомление с новым значением
        string.Join(", ", seen));                         // печатаем все уведомления
}

Console.WriteLine("\n== что можно внедрять в синглтон ==");

using (var provider = NewProvider(NewConfig(), validateScopes: true)) // проверки scope включены
{
    var options = provider.GetRequiredService<IOptions<ShopOptions>>();       // IOptions — синглтон
    var monitor = provider.GetRequiredService<IOptionsMonitor<ShopOptions>>(); // монитор — тоже синглтон
    Check("IOptions и IOptionsMonitor внедряются в синглтон", // у них singleton-время жизни
        options.Value.TimeoutSeconds == 30 && monitor.CurrentValue.TimeoutSeconds == 30, // оба доступны
        $"IOptions={options.Value.TimeoutSeconds}, IOptionsMonitor={monitor.CurrentValue.TimeoutSeconds}"); // печатаем значения
}

using (var provider = new ServiceCollection()            // отдельный контейнер под проверку времени жизни
    .AddOptions<ShopOptions>()                           // те же опции
    .Bind(NewConfig().GetSection("Shop"))                // привязка секции
    .Services
    .AddSingleton<SnapshotConsumer>()                    // синглтон, которому нужен снимок
    .BuildServiceProvider(new ServiceProviderOptions
    {
        ValidateScopes = true                             // проверки scope включены
    }))
{
    string error;                                         // текст ошибки для IOptionsSnapshot
    try
    {
        _ = provider.GetRequiredService<SnapshotConsumer>(); // синглтон, которому нужен снимок
        error = "(исключения нет)";                        // сюда попасть не должны
    }
    catch (InvalidOperationException ex)                   // ожидаем отказ контейнера
    {
        error = ex.Message;                                // дословный текст ошибки
    }
    Check("IOptionsSnapshot — scoped: синглтон его не получит", // поэтому в фоновых сервисах его не используют
        error.Contains("Cannot consume scoped service"),    // ключевая часть сообщения
        error);                                            // полный текст ошибки
}


Console.WriteLine("\n== синглтон с IOptionsMonitor: снимок нельзя, монитор можно ==");

using (var provider = new ServiceCollection()            // отдельный контейнер под проверку синглтона
    .AddOptions<ShopOptions>()                           // те же опции
    .Bind(NewConfig().GetSection("Shop"))                // привязка секции
    .Services
    .AddSingleton<PriceFeed>()                           // синглтон, которому нужны живые настройки
    .BuildServiceProvider(new ServiceProviderOptions
    {
        ValidateScopes = true                             // проверки scope включены
    }))
{
    var feed = provider.GetRequiredService<PriceFeed>(); // синглтон с монитором создаётся
    Check("синглтон с IOptionsMonitor создаётся при ValidateScopes", // монитор — singleton, отказ не нужен
        feed.Endpoint == "https://api.example",          // значение из секции Shop
        $"Endpoint={feed.Endpoint}");                    // фактическое значение
}


Console.WriteLine("\n== валидация: DataAnnotations + ValidateOnStart ==");

{
    var config = NewConfig();                              // валидная конфигурация
    using var provider = NewProvider(config, tune => tune   // настраиваем проверки опций
        .ValidateDataAnnotations()                         // проверка по атрибутам [Required], [Range]
        .ValidateOnStart());                               // проверка при старте приложения, а не при запросе
    var validator = provider.GetRequiredService<IStartupValidator>(); // тот самый «стартовый» валидатор
    string result;                                         // итог проверки на старте
    try
    {
        validator.Validate();                              // хост вызывает это при запуске
        result = "прошло";                                 // валидные значения прошли
    }
    catch (OptionsValidationException ex)                  // ошибки собраны в одно исключение
    {
        result = ex.Message;                               // дословный текст
    }
    Check("валидная конфигурация проходит ValidateOnStart", // ожидаем отсутствие исключения
        result == "прошло",                               // сравнение с ожиданием
        result);                                           // печатаем результат
}

{
    var config = new ConfigurationBuilder()                // отдельная конфигурация с ошибкой
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Shop:TimeoutSeconds"] = "0",                 // нарушает [Range(1, 60)]
            ["Shop:RetryCount"] = "3",                     // в порядке
            ["Shop:Endpoint"] = "not-a-url"                // нарушает [Url]
        })
        .Build();
    using var provider = NewProvider(config, tune => tune  // те же проверки
        .ValidateDataAnnotations()                         // по атрибутам
        .ValidateOnStart());                               // на старте
    var validator = provider.GetRequiredService<IStartupValidator>(); // стартовый валидатор
    string message;                                        // текст ошибки
    try
    {
        validator.Validate();                              // запускаем проверку
        message = "(исключения нет)";                      // сюда попасть не должны
    }
    catch (OptionsValidationException ex)                  // ожидаем падение на старте
    {
        message = ex.Message;                              // дословный текст: какие свойства не прошли
    }
    Check("невалидная конфигурация валит старт приложения", // сервис не поднимется с плохим конфигом
        message.Contains("TimeoutSeconds") && message.Contains("Endpoint"), // оба поля в сообщении
        message);                                          // полный текст ошибки
}

Console.WriteLine("\n== валидация: FluentValidation и IValidateOptions ==");

{
    var config = new ConfigurationBuilder()                // конфигурация с кросс-полевой ошибкой
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Shop:TimeoutSeconds"] = "10",                // таймаут 10 секунд
            ["Shop:RetryCount"] = "5",                     // пять повторов при таймауте 10 — не пройдёт правило
            ["Shop:Endpoint"] = "https://api.example"      // адрес валиден
        })
        .Build();
    var validator = new ShopOptionsValidator();            // валидатор FluentValidation как отдельный класс
    using var provider = NewProvider(config, tune => tune  // подключаем валидатор к опциям
        .Validate(options => validator.Validate(options).IsValid, // делегат вызывает FluentValidation
            "ShopOptions не прошёл правила FluentValidation")     // текст ошибки для разработчика
        .ValidateOnStart());                               // проверка на старте
    string message;                                        // текст ошибки
    try
    {
        provider.GetRequiredService<IOptions<ShopOptions>>().Value.ToString(); // первое обращение к значению
        message = "(исключения нет)";                      // сюда попасть не должны
    }
    catch (OptionsValidationException ex)                  // ожидаем ошибку валидации
    {
        message = ex.Message;                              // дословный текст
    }
    Check("FluentValidation валит конфигурацию по своему правилу", // кросс-полевое правило сработало
        message.Contains("FluentValidation") || message.Contains("RetryCount"), // правило упомянуто в тексте
        message);                                          // полный текст ошибки
}

{
    var config = new ConfigurationBuilder()                // конфигурация с «неправильной» схемой
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Shop:TimeoutSeconds"] = "30",                // таймаут валиден
            ["Shop:RetryCount"] = "3",                     // повторы валидны
            ["Shop:Endpoint"] = "http://api.example"       // http вместо https — нарушение своей проверки
        })
        .Build();
    var services = new ServiceCollection();                // контейнер для этой проверки
    services.AddOptions<ShopOptions>()                     // те же опции
        .Bind(config.GetSection("Shop"))                   // привязка секции
        .ValidateOnStart();                                // проверка на старте
    services.AddSingleton<IValidateOptions<ShopOptions>, EndpointSchemeValidator>(); // свой валидатор в DI
    using var provider = services.BuildServiceProvider();  // собираем провайдер
    var validator = provider.GetRequiredService<IStartupValidator>(); // стартовый валидатор
    string message;                                        // текст ошибки
    try
    {
        validator.Validate();                              // запускаем проверку всех IValidateOptions
        message = "(исключения нет)";                      // сюда попасть не должны
    }
    catch (OptionsValidationException ex)                  // ожидаем падение на старте
    {
        message = ex.Message;                              // дословный текст
    }
    Check("свой IValidateOptions участвует в ValidateOnStart", // регистрация в DI — этого достаточно
        message.Contains("https://"),                       // в тексте наше сообщение
        message);                                          // полный текст ошибки
}

Console.WriteLine("\n== цена опций: аллокации и время на 200 000 чтений ==");

const int N = 200_000;                                  // число чтений в каждом замере
double MeasureMs(Func<int> read, out long bytes)        // локальная функция: время и байты на N чтений
{
    for (var i = 0; i < 1_000; i++) read();             // прогрев: JIT и первые обращения к кэшу значений
    var sw = new Stopwatch();                           // часы создаём до замера байтов, чтобы не попали в счёт
    var before = GC.GetAllocatedBytesForCurrentThread(); // выделено байт до замера
    sw.Start();                                         // запускаем часы
    for (var i = 0; i < N; i++) read();                 // N чтений подряд
    sw.Stop();                                          // останавливаем часы
    bytes = GC.GetAllocatedBytesForCurrentThread() - before; // выделено байт за замер
    return sw.Elapsed.TotalMilliseconds;                // миллисекунды на N чтений
}

using (var priceProvider = NewProvider(NewConfig()))     // провайдер с опциями для замеров
{
    var priceOptions = priceProvider.GetRequiredService<IOptions<ShopOptions>>(); // IOptions: значение уже посчитано
    var priceMonitor = priceProvider.GetRequiredService<IOptionsMonitor<ShopOptions>>(); // монитор: значение из кэша
    var directOptions = new ShopOptions { TimeoutSeconds = 30 }; // обычный объект для сравнения

    var optionsMs = MeasureMs(() => priceOptions.Value.TimeoutSeconds, out var optionsBytes); // чтение через IOptions
    var monitorMs = MeasureMs(() => priceMonitor.CurrentValue.TimeoutSeconds, out var monitorBytes); // чтение через монитор
    var directMs = MeasureMs(() => directOptions.TimeoutSeconds, out var directBytes); // чтение обычного свойства

    Check("чтение IOptions.Value не аллоцирует",         // Value — свойство, значение берётся из кэша
        optionsBytes == 0,                              // ноль байт за 200 000 чтений
        $"{optionsMs:F1} мс, {optionsBytes} Б");        // фактические миллисекунды и байты
    Check("чтение IOptionsMonitor.CurrentValue не аллоцирует", // CurrentValue тоже без новых объектов
        monitorBytes == 0,                              // ноль байт за 200 000 чтений
        $"{monitorMs:F1} мс, {monitorBytes} Б");        // фактические миллисекунды и байты
    Check("прямое чтение свойства не аллоцирует",        // поле объекта — самый дешёвый вариант
        directBytes == 0,                               // ноль байт за 200 000 чтений
        $"{directMs:F1} мс, {directBytes} Б");          // фактические миллисекунды и байты
    Check("Value и CurrentValue отдают один и тот же экземпляр", // обёртки не создают копию на каждое чтение
        ReferenceEquals(priceOptions.Value, priceOptions.Value) && ReferenceEquals(priceMonitor.CurrentValue, priceMonitor.CurrentValue), // сравниваем ссылки
        $"{priceOptions.Value.GetType().Name} / {priceMonitor.CurrentValue.GetType().Name}"); // тип объекта опций
}

Console.WriteLine($"\nвсего проверок: {total}, расхождений: {fail}"); // сводка по стенду
Environment.ExitCode = fail == 0 ? 0 : 1;                              // код возврата: 0 — всё сошлось


// Класс опций: сюда привязывается секция конфигурации "Shop".
sealed class ShopOptions
{
    [Range(1, 60)]                                        // таймаут от 1 до 60 секунд
    public int TimeoutSeconds { get; set; }               // сколько ждём внешний вызов

    [Range(0, 10)]                                        // повторов не больше десяти
    public int RetryCount { get; set; }                   // сколько раз повторяем запрос

    [Required]                                            // адрес обязателен
    [Url]                                                 // и должен быть похож на URL
    public string Endpoint { get; set; } = "";            // адрес внешнего сервиса
}

// Синглтон, которому нужен IOptionsSnapshot: контейнер обязан отказать при ValidateScopes.
sealed class SnapshotConsumer(IOptionsSnapshot<ShopOptions> snapshot)
{
    public ShopOptions Value => snapshot.Value;           // снимок берётся один раз на scope
}

// Синглтон с живыми настройками: монитор живёт столько же, сколько он, и отказа нет.
sealed class PriceFeed(IOptionsMonitor<ShopOptions> options)
{
    public string Endpoint => options.CurrentValue.Endpoint; // читается при каждом обращении
}

// Правила FluentValidation: проверки в коде, включая кросс-полевые.
sealed class ShopOptionsValidator : AbstractValidator<ShopOptions>
{
    public ShopOptionsValidator()
    {
        RuleFor(o => o.Endpoint)                          // правило для адреса
            .NotEmpty()                                   // адрес обязателен
            .Must(e => e.StartsWith("https://", StringComparison.Ordinal)) // только https
            .WithMessage("Endpoint должен начинаться с https://"); // текст для разработчика
        RuleFor(o => o.RetryCount)                        // правило для повторов
            .Must((o, retry) => retry <= o.TimeoutSeconds / 5) // кросс-полевая проверка
            .WithMessage("RetryCount больше, чем позволяет TimeoutSeconds"); // текст ошибки
    }
}

// Своя проверка через IValidateOptions: обычный класс, который живёт в DI.
sealed class EndpointSchemeValidator : IValidateOptions<ShopOptions>
{
    public ValidateOptionsResult Validate(string? name, ShopOptions options) // вызывается при создании опций
    {
        var ok = options.Endpoint.StartsWith("https://", StringComparison.Ordinal); // нужен https
        return ok                                          // всё хорошо?
            ? ValidateOptionsResult.Success                 // успех
            : ValidateOptionsResult.Fail($"Endpoint '{options.Endpoint}' должен начинаться с https://"); // ошибка с текстом
    }
}

