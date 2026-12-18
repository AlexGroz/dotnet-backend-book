// Стенд главы 10 «Наблюдаемость распределённой системы».
//
// Вопросы, на которые отвечает прогон (а не память):
//   1. Один ли trace у цепочки из трёх сервисов (gateway → orders → billing) и какие спаны её составляют.
//   2. Какой заголовок реально приходит в листовой сервис (W3C traceparent) и чей это parent-id.
//   3. Содержит ли лог записи trace-id текущего спана.
//   4. Как выглядит метрика-счётчик с тегом и observable-gauge «длина очереди».
//   5. Что показывают liveness и readiness, когда соседний сервис лёг.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Trace;

var failures = 0;                                                                        // счётчик расхождений
var checks = 0;                                                                          // счётчик проверок

void Check(string name, bool ok, string details)                                         // печать одной проверки
{
    Console.WriteLine((ok ? "ok    " : "ПРОВАЛ") + " | " + name + " | " + details);      // строка результата
    checks++;                                                                            // ещё одна проверка
    if (!ok) failures++;                                                                 // расхождение запоминаем
}

var spans = new ConcurrentDictionary<ActivitySpanId, Activity>();                        // спаны: каждый провайдер видит все источники
var logRecords = new ConcurrentBag<(string Service, string Template, string Scopes)>();  // перехваченные записи логов
var billingTraceparent = "";                                                             // traceparent, дошедший до billing
var billingUrl = "";                                                                     // адрес billing, узнаем после старта
var ordersUrl = "";                                                                      // адрес orders


// --- единый конструктор сервиса: логи, трассировка, health ---
WebApplication Build(string name, Action<WebApplication> routes, string? readinessPath = null)
{
    var builder = WebApplication.CreateBuilder();                    // отдельный хост в своём процессе-сервисе
    builder.WebHost.UseUrls("http://127.0.0.1:0");                   // порт выберет ОС
    builder.Logging.ClearProviders();                                // свои логи — только в общую коллекцию
    builder.Logging.SetMinimumLevel(LogLevel.Information);           // info и выше
    builder.Logging.AddProvider(new CaptureLoggerProvider(name, logRecords));   // перехват записей логов
    builder.Services.Configure<LoggerFactoryOptions>(o =>                 // какие поля спана попадут в scope логов
        o.ActivityTrackingOptions = ActivityTrackingOptions.TraceId | ActivityTrackingOptions.SpanId);   // trace-id и span-id
    builder.Services.AddHttpClient();                                // HttpClient из DI — его видят инструментации
    var health = builder.Services.AddHealthChecks();                 // сервис проверок здоровья
    health.AddCheck("self", () => HealthCheckResult.Healthy("процесс отвечает"), tags: new[] { "live" });   // liveness
    if (readinessPath is not null)                                   // у orders есть сосед — billing
    {
        health.AddAsyncCheck("billing", async ct =>                  // readiness зависит от соседа
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(500) };   // короткий таймаут
            try
            {
                var response = await client.GetAsync(billingUrl + readinessPath, ct);   // стучимся в соседа по его адресу
                return response.IsSuccessStatusCode                           // ответил 200 — готовы
                    ? HealthCheckResult.Healthy("сосед отвечает")
                    : HealthCheckResult.Unhealthy("сосед ответил " + (int)response.StatusCode);
            }
            catch (Exception ex)
            {
                return HealthCheckResult.Unhealthy("сосед недоступен: " + ex.GetType().Name);   // вот так readiness и падает
            }
        }, tags: new[] { "ready" });
    }
    builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing     // SDK трассировки
        .AddSource("demo.orders")                                          // свой ActivitySource
        .AddAspNetCoreInstrumentation()                                    // спаны входящих HTTP-запросов
        .AddHttpClientInstrumentation()                                    // спаны исходящих HTTP-вызовов
        .AddProcessor(new SpanCollector(spans)));                          // все спаны — в общую коллекцию
    var app = builder.Build();                                       // собрали приложение
    routes(app);                                                     // маршруты сервиса
    return app;                                                      // вернули собранный, но ещё не запущенный хост
}

// --- метрики: счётчик с тегом и observable-gauge длины очереди ---
using var meter = new Meter("demo.metrics");                         // свой Meter
var ordersCreated = meter.CreateCounter<long>("orders.created");     // счётчик оформленных заказов
var queue = new ConcurrentQueue<int>();                              // очередь сообщений (её длину и меряем)
var queueGauge = meter.CreateObservableGauge("queue.length", () => queue.Count);   // gauge «лаг» очереди
var measurements = new List<(string Name, double Value, string Tags)>();   // что записал MeterListener (в порядке записи)
void Record(string name, double value, string tags)                  // запись измерения под замком
{
    lock (measurements) measurements.Add((name, value, tags));       // порядок измерений важен для проверок
}

List<(string Name, double Value, string Tags)> Snapshot()             // снимок измерений целиком
{
    lock (measurements) return measurements.ToList();                // копия под тем же замком
}

using var listener = new MeterListener();                            // слушатель измерений BCL
listener.InstrumentPublished = (instrument, l) =>                    // включаем всё, что из нашего Meter
{
    if (instrument.Meter.Name == "demo.metrics") l.EnableMeasurementEvents(instrument);   // наш Meter
};
listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>   // синхронные измерения
    Record(instrument.Name, value, string.Join(",", tags.ToArray().Select(t => t.Key + "=" + t.Value))));
listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) =>    // gauge отдаёт int
    Record(instrument.Name, value, string.Join(",", tags.ToArray().Select(t => t.Key + "=" + t.Value))));
listener.Start();                                                    // начали слушать


// --- три сервиса: billing (лист) ← orders ← gateway ---
var billing = Build("billing", app =>
{
    app.MapGet("/ping", () => Results.Ok(new { ok = true }));        // дешёвая проверка живости
    app.MapPost("/charge", (HttpContext ctx, ILoggerFactory logs) =>
    {
        billingTraceparent = ctx.Request.Headers["traceparent"].ToString();   // что реально пришло по проводу
        logs.CreateLogger("billing").LogInformation("списание выполнено");    // запись в лог — ищем в ней trace-id
        return Results.Ok(new { charged = true });                    // ответ биллинга
    });
});

var orders = Build("orders", app =>
{
    app.MapGet("/order", async (IHttpClientFactory factory, ILoggerFactory logs) =>
    {
        var client = factory.CreateClient();                          // клиент из DI: его вызовы попадут в трейс
        await client.PostAsJsonAsync($"{billingUrl}/charge", new { orderId = 42 });   // вызов соседа по цепочке
        ordersCreated.Add(1, new KeyValuePair<string, object?>("service", "orders")); // метрика с тегом сервиса
        logs.CreateLogger("orders").LogInformation("заказ оформлен"); // лог заказа
        return Results.Ok(new { ordered = true });                    // ответ сервиса
    });
}, readinessPath: "/ping");                                          // readiness зависит от billing: стучимся в его /ping

var gateway = Build("gateway", app =>
{
    app.MapGet("/checkout", async (IHttpClientFactory factory) =>
    {
        var client = factory.CreateClient();                          // клиент шлюза
        var response = await client.GetAsync($"{ordersUrl}/order");   // вызов orders
        return Results.Ok(new { checkout = response.IsSuccessStatusCode });   // ответ наружу
    });
});

await billing.StartAsync();                                          // поднимаем лист
billingUrl = billing.Urls.First();                                   // http://127.0.0.1:PORT — реальный адрес
await orders.StartAsync();                                           // поднимаем средний сервис
ordersUrl = orders.Urls.First();                                     // его адрес
await gateway.StartAsync();                                          // и шлюз

// --- 1. Один запрос через три сервиса ---
using var outside = new HttpClient();                                // «пользователь» снаружи
var answer = await outside.GetFromJsonAsync<Dictionary<string, bool>>($"{gateway.Urls.First()}/checkout");   // GET /checkout
await Task.Delay(200);                                               // даём спанам закрыться

var distinctTraces = spans.Values.Select(s => s.TraceId).Distinct().ToList();   // сколько разных trace у одного запроса
Check("вся цепочка из трёх сервисов — один trace", distinctTraces.Count == 1 && spans.Count >= 6,
    $"trace {distinctTraces.FirstOrDefault()}, спанов {spans.Count}");
Check("ответ шлюза — успех", answer is not null && answer["checkout"], answer?["checkout"].ToString() ?? "null");

var serverPaths = spans.Values.Where(s => s.Kind == ActivityKind.Server)   // серверные спаны цепочки
    .Select(s => s.GetTagItem("url.path")?.ToString() ?? s.DisplayName).ToList();   // путь запроса (или имя спана)
Check("в trace есть серверные спаны всех трёх сервисов",
    serverPaths.Contains("/checkout") && serverPaths.Contains("/order") && serverPaths.Contains("/charge"),
    string.Join(" · ", serverPaths.OrderBy(p => p)));
Check("в trace три серверных и три клиентских спана",
    spans.Values.Count(s => s.Kind == ActivityKind.Server) == 3 && spans.Values.Count(s => s.Kind == ActivityKind.Client) == 3,
    $"server {spans.Values.Count(s => s.Kind == ActivityKind.Server)}, client {spans.Values.Count(s => s.Kind == ActivityKind.Client)}");


// --- 2. Что реально пришло по проводу в листовой сервис ---
var tp = billingTraceparent.Split('-');                              // W3C traceparent: version-traceid-spanid-flags
var chargeClientSpan = spans.Values.FirstOrDefault(s => s.Kind == ActivityKind.Client && (s.GetTagItem("url.full")?.ToString() ?? "").EndsWith("/charge"));   // клиентский спан вызова billing
Check("traceparent пришёл формата W3C и с тем же trace-id",
    tp.Length == 4 && tp[1] == distinctTraces[0].ToHexString(), billingTraceparent);
Check("parent-id в traceparent — спан клиентского вызова orders→billing",
    chargeClientSpan is not null && tp.Length == 4 && tp[2] == chargeClientSpan.SpanId.ToHexString(),
    $"parent-id {tp.ElementAtOrDefault(2)}, спан клиента {chargeClientSpan?.SpanId.ToHexString() ?? "не найден"}");

var orderServerSpan = spans.Values.FirstOrDefault(s => s.Kind == ActivityKind.Server && (s.GetTagItem("url.path")?.ToString() ?? "") == "/order");   // серверный спан orders
Check("спан сервиса включает время ожидания соседа",                                 // виновник виден по разнице длительностей
    orderServerSpan is not null && chargeClientSpan is not null && orderServerSpan.Duration >= chargeClientSpan.Duration,
    $"сервер /order {orderServerSpan?.Duration.TotalMilliseconds:0.0} мс, клиент /charge {chargeClientSpan?.Duration.TotalMilliseconds:0.0} мс");

// --- 3. Лог содержит trace-id текущего спана ---
var traceHex = distinctTraces[0].ToHexString();
var withTrace = logRecords.FirstOrDefault(r => r.Scopes.Contains("TraceId=" + traceHex));   // запись, в которой есть наш trace
Check("в логе есть trace-id текущего спана", !string.IsNullOrEmpty(withTrace.Service),
    $"записей {logRecords.Count}, с trace — {logRecords.Count(r => r.Scopes.Contains("TraceId=" + traceHex))}; ключи: {Keys(logRecords.Select(r => r.Scopes).FirstOrDefault() ?? "")}");

// --- 4. Метрики: счётчик с тегом и observable-gauge ---
Check("счётчик заказов записал 1 с тегом service=orders",
    Snapshot().Any(m => m.Name == "orders.created" && m.Value == 1 && m.Tags == "service=orders"),
    string.Join(" | ", Snapshot().Where(m => m.Name == "orders.created").Select(m => m.Value + " {" + m.Tags + "}")));

for (var i = 0; i < 50; i++) queue.Enqueue(i);                       // в очередь накопилось 50 сообщений
listener.RecordObservableInstruments();                              // просим инструменты отдать текущие значения
var queued = Snapshot().Where(m => m.Name == "queue.length").Select(m => m.Value).LastOrDefault();   // последнее измерение
Check("gauge длины очереди показывает 50 сообщений", queued == 50, queued.ToString());
while (queue.TryDequeue(out _)) { }                                  // разобрали очередь
listener.RecordObservableInstruments();                              // снова снимаем значения
var drained = Snapshot().Where(m => m.Name == "queue.length").Select(m => m.Value).LastOrDefault();
Check("после разбора очереди gauge равен 0", drained == 0, drained.ToString());

// --- 5. Health: liveness против readiness, когда сосед жив и когда лёг ---
var hc = orders.Services.GetRequiredService<HealthCheckService>();   // сервис проверок из DI
var live = await hc.CheckHealthAsync(r => r.Tags.Contains("live"));  // только liveness
var readyUp = await hc.CheckHealthAsync(r => r.Tags.Contains("ready"));   // readiness при живом billing
Check("liveness Healthy при живом соседе", live.Status == HealthStatus.Healthy, live.Status.ToString());
Check("readiness Healthy, когда сосед отвечает", readyUp.Status == HealthStatus.Healthy, readyUp.Status.ToString());

await billing.StopAsync();                                           // роняем листовой сервис
var liveAfter = await hc.CheckHealthAsync(r => r.Tags.Contains("live"));  // liveness смотрим снова
var readyDown = await hc.CheckHealthAsync(r => r.Tags.Contains("ready")); // и readiness
Check("liveness остаётся Healthy, когда сосед лёг", liveAfter.Status == HealthStatus.Healthy, liveAfter.Status.ToString());
var billingEntry = readyDown.Entries.TryGetValue("billing", out var entry) ? entry.Description : "";   // описание причины
Check("readiness становится Unhealthy, когда сосед недоступен", readyDown.Status == HealthStatus.Unhealthy,
    readyDown.Status + ": " + billingEntry);

await gateway.StopAsync();                                           // останавливаем остальные хосты
await orders.StopAsync();                                            // чтобы прогон завершился чисто

static string Keys(string scopes) => string.Join(",", scopes.Split(';').Select(p => p.Split('=')[0]).Take(8));   // какие ключи были в записи

Console.WriteLine($"Проверок: {checks}, расхождений: {failures}");   // итог прогона
return failures == 0 ? 0 : 1;                                        // код возврата

sealed class SpanCollector(ConcurrentDictionary<ActivitySpanId, Activity> sink) : BaseProcessor<Activity>   // процессор OpenTelemetry
{
    public override void OnEnd(Activity activity) => sink.TryAdd(activity.SpanId, activity);   // спан — в коллекцию (без дублей из соседних провайдеров)
}

sealed class CaptureLoggerProvider(string service, ConcurrentBag<(string Service, string Template, string Scopes)> sink)
    : ILoggerProvider, ISupportExternalScope                                          // ловим и внешние scope логов
{
    private IExternalScopeProvider? _scopes;                                          // провайдер scope от LoggerFactory
    public void SetScopeProvider(IExternalScopeProvider scopes) => _scopes = scopes;  // фабрика отдаёт его сама
    public ILogger CreateLogger(string categoryName) => new CaptureLogger(service, sink, () => _scopes);   // логгер категории
    public void Dispose() { }                                                         // освобождать нечего
}

sealed class CaptureLogger(string service, ConcurrentBag<(string Service, string Template, string Scopes)> sink,
    Func<IExternalScopeProvider?> scopes) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;   // scope хранит сам LoggerFactory
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;          // info и выше
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> formatter)
    {
        var pairs = state as IEnumerable<KeyValuePair<string, object?>>;                   // state — пары «ключ=значение»
        var text = new System.Text.StringBuilder(pairs is null ? "" : string.Join(";", pairs.Select(p => p.Key + "=" + p.Value)));   // сам state
        scopes()?.ForEachScope((scope, acc) =>                                            // добавляем все активные scope
        {
            if (scope is IEnumerable<KeyValuePair<string, object?>> sp)                   // scope — тоже пары ключ-значение
                ((System.Text.StringBuilder)acc!).Append("||").Append(string.Join(";", sp.Select(p => p.Key + "=" + p.Value)));   // склеили
        }, text);                                                                          // всё в один текст
        sink.Add((service, formatter(state, ex), text.ToString()));                       // запись — в общую коллекцию
    }
}

