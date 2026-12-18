// Стенд главы 14 «Шасси микросервиса и внешняя конфигурация».
//
// Вопросы, на которые отвечает прогон (а не память):
//   1. Одинаково ли подключается общее шасси в двух разных сервисах (health-проба, трассировка).
//   2. Порядок источников конфигурации: файл, файл среды, переменные окружения, командная строка.
//   3. Меняется ли значение на лету (reload) и кто это видит — IOptionsMonitor или IOptions.
//   4. Что делает стандартный обработчик ретраев из шасси с нестабильной зависимостью.
//   5. Не даёт ли сервис стартовать с неверной конфигурацией (ValidateOnStart).

using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Chassis;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

var failures = 0;                                                                  // счётчик расхождений
var checks = 0;                                                                    // счётчик проверок

void Check(string name, bool ok, string details)                                   // печать одной проверки
{
    Console.WriteLine((ok ? "ok    " : "ПРОВАЛ") + " | " + name + " | " + details); // строка результата
    checks++;                                                                      // ещё одна проверка
    if (!ok) failures++;                                                           // расхождение запоминаем
}

// --- файлы конфигурации во временном каталоге ---
var cfgDir = Path.Combine(Path.GetTempPath(), "chassis-probe-" + Environment.ProcessId);   // свой каталог на прогон
Directory.CreateDirectory(cfgDir);                                                 // создали
await File.WriteAllTextAsync(Path.Combine(cfgDir, "appsettings.json"),
    "{\"Shop\":{\"Mode\":\"file\",\"Greeting\":\"привет\",\"TimeoutSeconds\":30}}");   // базовый файл
await File.WriteAllTextAsync(Path.Combine(cfgDir, "appsettings.Production.json"),
    "{\"Shop\":{\"Mode\":\"production-file\"}}");                                  // файл среды Production

// --- 1. Порядок источников на одном и том же ключе Shop:Mode ---
Environment.SetEnvironmentVariable("Shop__Mode", null);                            // снимаем переменную окружения
var builder1 = WebApplication.CreateBuilder(new WebApplicationOptions
{
    ContentRootPath = cfgDir, EnvironmentName = "Production", Args = Array.Empty<string>(),   // только файлы
});
builder1.Logging.ClearProviders();                                                 // логи не нужны
var fileValue = builder1.Configuration["Shop:Mode"];                               // что победило из файлов
Check("файл среды важнее базового файла", fileValue == "production-file", fileValue ?? "null");

Environment.SetEnvironmentVariable("Shop__Mode", "env");                           // Shop__Mode -> Shop:Mode
var builder2 = WebApplication.CreateBuilder(new WebApplicationOptions
{
    ContentRootPath = cfgDir, EnvironmentName = "Production", Args = Array.Empty<string>(),   // файлы + переменная
});
builder2.Logging.ClearProviders();                                                 // логи не нужны
var envValue = builder2.Configuration["Shop:Mode"];                                // что победило теперь
Check("переменная окружения Shop__Mode важнее файлов", envValue == "env", envValue ?? "null");

var builder3 = WebApplication.CreateBuilder(new WebApplicationOptions
{
    ContentRootPath = cfgDir, EnvironmentName = "Production", Args = new[] { "--Shop:Mode=cmd" },   // ещё и аргумент
});
builder3.Logging.ClearProviders();                                                 // логи не нужны
var cmdValue = builder3.Configuration["Shop:Mode"];                                // кто победил в итоге
Check("командная строка важнее переменной окружения", cmdValue == "cmd", cmdValue ?? "null");

// --- 2. Нестабильная зависимость: первые два вызова отвечают 503, третий — 200 ---
var flakyAttempts = 0;                                                             // счётчик обращений к /flaky
var flakyBuilder = WebApplication.CreateBuilder();                                 // отдельный хост-«сосед»
flakyBuilder.WebHost.UseUrls("http://127.0.0.1:0");                                // порт выберет ОС
flakyBuilder.Logging.ClearProviders();                                             // логи не нужны
var flaky = flakyBuilder.Build();                                                  // собрали
flaky.MapGet("/flaky", () =>
{
    var attempt = Interlocked.Increment(ref flakyAttempts);                        // номер попытки
    return attempt < 3 ? Results.StatusCode(503) : Results.Ok(new { ok = true });  // 503, 503, потом 200
});
await flaky.StartAsync();                                                          // подняли «соседа»
var flakyUrl = flaky.Urls.First();                                                 // его адрес

// --- 3. Сервис orders: только шасси, никакой ручной обвязки ---
var ordersBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    ContentRootPath = cfgDir, EnvironmentName = "Production",                      // те же файлы конфигурации
});
ordersBuilder.WebHost.UseUrls("http://127.0.0.1:0");                               // порт выберет ОС
ordersBuilder.Logging.ClearProviders();                                            // свои логи не нужны
ordersBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ServiceName"] = "orders" });   // имя для трассировки
ordersBuilder.AddServiceDefaults();                                                // ТА ЖЕ строка, что и в billing
var orders = ordersBuilder.Build();                                                // собрали
orders.MapServiceDefaults();                                                       // health-проба из шасси
orders.MapGet("/ping", () => Results.Text(Activity.Current?.Source.Name ?? "нет спана"));   // есть ли текущий спан
await orders.StartAsync();                                                         // подняли
var ordersUrl = orders.Urls.First();                                               // его адрес

// --- 4. Сервис billing: то же шасси плюс свои опции и ручки ---
var billingBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    ContentRootPath = cfgDir, EnvironmentName = "Production",                      // та же конфигурация
});
billingBuilder.WebHost.UseUrls("http://127.0.0.1:0");                              // свой порт — не пересечься с orders
billingBuilder.Logging.ClearProviders();                                           // свои логи не нужны
billingBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ServiceName"] = "billing" });   // имя для трассировки
billingBuilder.AddServiceDefaults();                                               // то же шасси
billingBuilder.Services.AddOptions<ShopOptions>()                                  // свои опции сервиса
    .BindConfiguration("Shop")                                                     // привязка к секции Shop
    .Validate(o => o.TimeoutSeconds is >= 1 and <= 60, "TimeoutSeconds должен быть от 1 до 60")   // проверка значения
    .ValidateOnStart();                                                            // и проверка на старте
var billing = billingBuilder.Build();                                              // собрали
billing.MapServiceDefaults();                                                      // health-проба из шасси
billing.MapGet("/config", (IOptions<ShopOptions> once, IOptionsMonitor<ShopOptions> monitor) =>
    Results.Json(new { greetingOnce = once.Value.Greeting, greetingMonitor = monitor.CurrentValue.Greeting }));   // что видят IOptions и монитор
billing.MapGet("/call-flaky", async (IHttpClientFactory factory) =>
{
    using var client = factory.CreateClient("standard");                          // клиент из шасси — с ретраями
    using var response = await client.GetAsync(flakyUrl + "/flaky");              // нестабильный сосед
    return Results.Ok(new { status = (int)response.StatusCode });                 // каким кодом всё закончилось
});
await billing.StartAsync();                                                        // подняли
var billingUrl = billing.Urls.First();                                             // его адрес


using var http = new HttpClient();                                                 // клиент для проверок

// --- 5. Одинаковое шасси в двух сервисах ---
var liveOrders = (int)(await http.GetAsync(ordersUrl + "/health/live")).StatusCode;   // проба жизни orders
var liveBilling = (int)(await http.GetAsync(billingUrl + "/health/live")).StatusCode; // проба жизни billing
Check("health-проба из шасси отвечает в обоих сервисах",
    liveOrders == 200 && liveBilling == 200, $"orders {liveOrders}, billing {liveBilling}");

var ping = await http.GetStringAsync(ordersUrl + "/ping");                         // что видит обработчик orders
Check("трассировка из шасси активна: в обработчике есть спан",
    ping.Contains("Microsoft.AspNetCore"), ping);

// --- 6. Конфигурация на лету: IOptionsMonitor видит изменение файла, IOptions — нет ---
var before = await http.GetFromJsonAsync<Dictionary<string, string>>(billingUrl + "/config");   // значения до правки
Check("до правки файла Greeting берётся из файла",
    before is not null && before["greetingOnce"] == "привет", before?["greetingOnce"] ?? "null");

await File.WriteAllTextAsync(Path.Combine(cfgDir, "appsettings.Production.json"),
    "{\"Shop\":{\"Mode\":\"production-file\",\"Greeting\":\"здравствуй\"}}");      // правим файл среды на диске
await Task.Delay(1500);                                                            // ждём, пока файл перечитается
var after = await http.GetFromJsonAsync<Dictionary<string, string>>(billingUrl + "/config");   // значения после правки
Check("после правки файла IOptionsMonitor видит новое значение",
    after is not null && after["greetingMonitor"] == "здравствуй", after?["greetingMonitor"] ?? "null");
Check("IOptions остаётся со старым значением",
    after is not null && after["greetingOnce"] == "привет", after?["greetingOnce"] ?? "null");

// --- 7. Ретраи из шасси: 503, 503, 200 ---
var flakyCall = await http.GetFromJsonAsync<Dictionary<string, int>>(billingUrl + "/call-flaky");   // вызов нестабильного соседа
Check("клиент из шасси повторил запрос и получил 200",
    flakyCall is not null && flakyCall["status"] == 200 && flakyAttempts == 3,
    $"статус {flakyCall?["status"]}, попыток {flakyAttempts}");

// --- 8. Плохая конфигурация: сервис не стартует ---
var badBuilder = WebApplication.CreateBuilder();                                   // отдельный хост для проверки
badBuilder.Logging.ClearProviders();                                               // логи не нужны
badBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Shop:TimeoutSeconds"] = "0" });   // неверное значение
badBuilder.Services.AddOptions<ShopOptions>().BindConfiguration("Shop")            // те же опции
    .Validate(o => o.TimeoutSeconds is >= 1 and <= 60, "TimeoutSeconds должен быть от 1 до 60")   // и та же проверка
    .ValidateOnStart();                                                            // проверка на старте
var bad = badBuilder.Build();                                                      // собрали
var validateError = "";                                                            // что скажет старт
try
{
    await bad.StartAsync();                                                        // старт должен упасть
    validateError = "исключения не было";                                          // сюда попадать не должны
}
catch (Exception ex) when (ex is OptionsValidationException or AggregateException)
{
    validateError = ex.Message;                                                    // текст ошибки валидации
}
Check("с неверной конфигурацией сервис не стартует",
    validateError.Contains("TimeoutSeconds"), validateError.Length > 110 ? validateError[..110] : validateError);

await orders.StopAsync();                                                          // останавливаем хосты
await billing.StopAsync();                                                         // по одному
await flaky.StopAsync();                                                           // и «соседа»
Directory.Delete(cfgDir, recursive: true);                                         // временный каталог убираем

Console.WriteLine($"Проверок: {checks}, расхождений: {failures}");                  // итог прогона
return failures == 0 ? 0 : 1;                                                      // код возврата

sealed class ShopOptions                                                           // опции сервиса billing
{
    public string Mode { get; set; } = "";                                         // режим (источник конфигурации)
    public string Greeting { get; set; } = "";                                     // приветствие — меняется на лету
    public int TimeoutSeconds { get; set; } = 30;                                  // таймаут, проверяется валидацией
}

