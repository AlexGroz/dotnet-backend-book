// Стенд главы 15 «Сквозной разбор и вопросы на интервью».
//
// Вопросы, на которые отвечает прогон (а не память):
//   1. Сколько стоит цепочка вызовов «в лоб» и сколько — параллельные обращения к двум сервисам.
//   2. Закон Литтла на настоящем трафике: 100 rps и 100 мс — сколько запросов в полёте.
//   3. Во что превращаются ретраи, когда зависимость отказывает: 20% отказов → сколько попыток.
//   4. Доступность цепочки из четырёх сервисов как произведение и что даёт повторная попытка.
//   5. Что делает очередь с задержкой при перегрузке 120 rps на ёмкости 100 rps и что даёт сброс.

using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

var failures = 0;                                                                  // счётчик расхождений
var checks = 0;                                                                    // счётчик проверок

void Check(string name, bool ok, string details)                                   // печать одной проверки
{
    Console.WriteLine((ok ? "ok    " : "ПРОВАЛ") + " | " + name + " | " + details); // строка результата
    checks++;                                                                      // ещё одна проверка
    if (!ok) failures++;                                                           // расхождение запоминаем
}

// --- Четыре сервиса магазина: шлюз, orders, inventory, payments ---
var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };                  // общий клиент стенда
string inventoryUrl = "", paymentsUrl = "", ordersUrl = "", gatewayUrl = "";       // адреса узнаём после старта
var inFlight = 0;                                                                  // сколько запросов сейчас в системе

WebApplication Build(string name)                                                  // одинаковый хост для всех сервисов
{
    var b = WebApplication.CreateBuilder();                                        // обычный конструктор
    b.WebHost.UseUrls("http://127.0.0.1:0");                                       // порт выберет ОС
    b.Logging.ClearProviders();                                                    // логи не нужны
    return b.Build();                                                              // собрали
}

var inventory = Build("inventory");                                                // сервис склада
inventory.MapGet("/reserve", async () => { await Task.Delay(30); return Results.Ok(new { ok = true }); });   // 30 мс на проверку остатка
await inventory.StartAsync();                                                      // подняли
inventoryUrl = inventory.Urls.First();                                             // адрес склада

var payments = Build("payments");                                                  // сервис платежей
payments.MapGet("/charge", async () => { await Task.Delay(50); return Results.Ok(new { ok = true }); });     // 50 мс на списание
await payments.StartAsync();                                                       // подняли
paymentsUrl = payments.Urls.First();                                               // адрес платежей

var orders = Build("orders");                                                      // сервис заказов
orders.MapGet("/order", async (string? mode) =>
{
    await Task.Delay(40);                                                          // 40 мс локальной работы заказа
    if (mode == "par")                                                             // параллельный вариант
    {
        var a = http.GetAsync(inventoryUrl + "/reserve");                          // поход в склад
        var b = http.GetAsync(paymentsUrl + "/charge");                            // одновременно — в платежи
        await Task.WhenAll(a, b);                                                  // ждём оба
    }
    else                                                                           // последовательный вариант
    {
        await http.GetAsync(inventoryUrl + "/reserve");                            // сначала склад
        await http.GetAsync(paymentsUrl + "/charge");                              // потом платежи
    }
    return Results.Ok(new { ok = true });                                          // заказ принят
});
await orders.StartAsync();                                                         // подняли
ordersUrl = orders.Urls.First();                                                   // адрес заказов

var gateway = Build("gateway");                                                    // шлюз на входе
gateway.MapGet("/checkout", async (string? mode) =>
{
    Interlocked.Increment(ref inFlight);                                           // запрос вошёл в систему
    try
    {
        await Task.Delay(10);                                                      // проверка токена и лимитов в шлюзе
        using var response = await http.GetAsync(ordersUrl + "/order?mode=" + (mode ?? "seq"));   // шлюз → orders
        return Results.Ok(new { ok = true });                                      // вернули итог
    }
    finally
    {
        Interlocked.Decrement(ref inFlight);                                       // запрос систему покинул
    }
});
await gateway.StartAsync();                                                        // подняли
gatewayUrl = gateway.Urls.First();                                                 // адрес шлюза


// --- 1. Цепочка вызовов: последовательно против параллельно ---
async Task<double> MeasureMedianMs(string url, int runs)                           // медиана нескольких прогонов
{
    var times = new List<double>();                                                // времена прогонов
    for (var i = 0; i < runs; i++)                                                 // каждый прогон
    {
        var sw = Stopwatch.StartNew();                                             // засекли время
        using var response = await http.GetAsync(url);                             // прошли всю цепочку
        sw.Stop();                                                                 // остановили
        response.EnsureSuccessStatusCode();                                        // 200 обязателен
        times.Add(sw.Elapsed.TotalMilliseconds);                                   // запомнили время
    }
    times.Sort();                                                                  // медиана устойчива к выбросам
    return times[times.Count / 2];                                                 // середина списка
}

await MeasureMedianMs(gatewayUrl + "/checkout?mode=seq", 2);                       // прогрев: JIT, пулы соединений
await MeasureMedianMs(gatewayUrl + "/checkout?mode=par", 2);                       // прогрев параллельного пути
var seqMs = await MeasureMedianMs(gatewayUrl + "/checkout?mode=seq", 5);           // последовательная цепочка
var parMs = await MeasureMedianMs(gatewayUrl + "/checkout?mode=par", 5);           // параллельные вызовы
Check("последовательно: 10 + 40 + 30 + 50 = 130 мс плюс сеть", seqMs is >= 130 and <= 180,
    seqMs.ToString("0.0") + " мс");
Check("параллельно: 10 + 40 + max(30, 50) = 100 мс плюс сеть", parMs is >= 100 and <= 150,
    parMs.ToString("0.0") + " мс");
Check("параллельный вызов экономит ≈30 мс", parMs < seqMs && seqMs - parMs is >= 25 and <= 45,
    (seqMs - parMs).ToString("0.0") + " мс");

// --- 2. Закон Литтла на настоящем трафике: 100 rps в течение 2 с ---
var latencies = new ConcurrentBag<double>();                                       // длительности 200 запросов
var samples = new ConcurrentBag<int>();                                            // пробы «сколько в полёте»
var trafficTasks = new List<Task>();                                               // все запущенные запросы
var sampling = 1;                                                                  // флаг: сэмплер ещё работает

var sampler = Task.Run(async () =>                                                 // сэмплер читает счётчик
{
    while (Volatile.Read(ref sampling) == 1)                                       // пока идёт нагрузка
    {
        samples.Add(Volatile.Read(ref inFlight));                                  // сколько запросов сейчас в системе
        await Task.Delay(25);                                                      // 40 проб в секунду
    }
});

for (var i = 0; i < 200; i++)                                                      // за 2 с отправим 200 запросов
{
    await Task.Delay(10);                                                          // ровно 100 запросов в секунду
    trafficTasks.Add(Task.Run(async () =>
    {
        var sw = Stopwatch.StartNew();                                             // время одного запроса
        using var response = await http.GetAsync(gatewayUrl + "/checkout?mode=par");   // полная цепочка
        response.EnsureSuccessStatusCode();                                        // ошибок быть не должно
        latencies.Add(sw.Elapsed.TotalMilliseconds);                               // запомнили длительность
    }));
}
await Task.WhenAll(trafficTasks);                                                  // дождались все 200
Volatile.Write(ref sampling, 0);                                                   // останавливаем сэмплер
await sampler;                                                                     // дождались его

var avgLatencyMs = latencies.Average();                                            // средняя длительность запроса
var avgInFlight = samples.Average();                                               // среднее «в полёте»
var littlePredicted = 100 * avgLatencyMs / 1000;                                   // L = λ × W: 100 rps × W секунд
Check("за 2 с при 100 rps ушло 200 запросов, все успешны", latencies.Count == 200,
    "запросов " + latencies.Count);
Check("средняя длительность цепочки ≈100 мс", avgLatencyMs is >= 95 and <= 140,
    avgLatencyMs.ToString("0.0") + " мс");
Check("в полёте ≈ L = λ × W ≈ 10", Math.Abs(avgInFlight - littlePredicted) < 2,
    $"в среднем в полёте {avgInFlight:0.0}, λ × W = {littlePredicted:0.0}");

// --- 3. Ретраи: 20% отказов, до трёх попыток — во что превращается нагрузка ---
var rng = new Random(42);                                                          // фиксированный seed — прогон воспроизводим
const int Requests = 100_000;                                                      // столько заявок прогоняем
long attemptsTotal = 0;                                                            // сумма попыток по всем заявкам
var failed = 0;                                                                    // заявки, которым не помогли и три попытки
for (var i = 0; i < Requests; i++)                                                 // каждая заявка
{
    var attempts = 1;                                                              // первая попытка
    while (true)                                                                   // до успеха или третьей неудачи
    {
        if (rng.NextDouble() >= 0.2) break;                                        // попытка удалась (80%) — заявка обслужена
        if (attempts == 3) { failed++; break; }                                    // третья неудача — заявка потеряна
        attempts++;                                                                // отказ — ещё одна попытка
    }
    attemptsTotal += attempts;                                                     // копим число попыток
}
var avgAttempts = (double)attemptsTotal / Requests;                                // среднее число попыток на заявку
var failedPct = 100.0 * failed / Requests;                                         // доля потерянных заявок, %
Check("ретраи при 20% отказов: 1 + 0.2 + 0.04 = 1.24 попытки",
    Math.Abs(avgAttempts - 1.24) < 0.01, avgAttempts.ToString("0.000"));
Check("100 rps к сервису с ретраями — это ≈124 rps у соседа, теряется 0,8% (0,2³)",
    Math.Abs(100 * avgAttempts - 124) < 1 && Math.Abs(failedPct - 0.8) < 0.1,
    (100 * avgAttempts).ToString("0.0") + " rps, потерь " + failedPct.ToString("0.00") + "%");

// --- 4. Доступность цепочки как произведение ---
var p = 0.999;                                                                     // доступность одного сервиса
var chain = Math.Pow(p, 4);                                                        // четыре сервиса в цепочке последовательно
var monthMinutes = 30 * 24 * 60;                                                   // 43 200 минут в 30-дневном месяце
var downtimeMin = (1 - chain) * monthMinutes;                                      // простой цепочки за месяц
var singleMin = (1 - p) * monthMinutes;                                            // простой одного сервиса за месяц
Check("0.999^4 = 0.996006", Math.Abs(chain - 0.996005996) < 1e-9, chain.ToString("0.000000"));
Check("простой цепочки ≈172,5 мин в месяц против 43,2 у одного",
    Math.Abs(downtimeMin - 172.6) < 0.2 && Math.Abs(singleMin - 43.2) < 0.05,
    $"{downtimeMin:0.0} мин против {singleMin:0.0} мин");
var call = 1 - Math.Pow(1 - p, 2);                                                 // вызов с одной повторной попыткой: 1 − 0.001²
var chainRetry = Math.Pow(call, 4);                                                // та же цепочка из четырёх вызовов
var downtimeRetrySec = (1 - chainRetry) * monthMinutes * 60;                       // простой в секундах
Check("одна повторная попытка: 0.999999 на вызов, ≈10 с простоя за месяц",
    Math.Abs(downtimeRetrySec - 10.4) < 0.1, downtimeRetrySec.ToString("0.0") + " с");


// --- 5. Перегрузка: 120 rps приходят, сервер успевает 100 rps ---
const int Ticks = 500;                                                             // 5 секунд шагами по 10 мс
var backlog = 0; var processed = 0; var maxBacklog = 0; var arrived = 0;           // очередь, обработано, пик, пришло
for (var tick = 1; tick <= Ticks; tick++)                                          // каждый такт
{
    var nowArrived = (int)(0.12 * tick * 10) - arrived;                            // 120 rps = 0.12 заявки за миллисекунду
    arrived += nowArrived;                                                         // сколько всего пришло
    backlog += nowArrived;                                                         // все принятые встают в очередь
    if (backlog > 0) { backlog--; processed++; }                                   // сервер обрабатывает одну заявку за такт = 100 rps
    maxBacklog = Math.Max(maxBacklog, backlog);                                    // запомнили пик
}
var tailLatencyMs = backlog * 10;                                                  // ожидание последнего в очереди
Check("перегрузка 120 rps при ёмкости 100: очередь растёт до 100 за 5 с",
    backlog == 100, "очередь " + backlog);
Check("ожидание в конце очереди ≈ 1 с (100 × 10 мс)",
    tailLatencyMs == 1000, tailLatencyMs + " мс");

backlog = 0; processed = 0; maxBacklog = 0; arrived = 0; var rejected = 0;         // тот же прогон, но со сбросом
for (var tick = 1; tick <= Ticks; tick++)                                          // каждый такт
{
    var nowArrived = (int)(0.12 * tick * 10) - arrived;                            // те же 120 rps на входе
    arrived += nowArrived;                                                         // сколько всего пришло
    for (var k = 0; k < nowArrived; k++)                                           // каждая новая заявка
    {
        if (backlog >= 50) rejected++;                                             // очередь полна — отказ (503)
        else backlog++;                                                            // иначе в очередь
    }
    maxBacklog = Math.Max(maxBacklog, backlog);                                    // пик очереди — до обработки такта
    if (backlog > 0) { backlog--; processed++; }                                   // сервер по-прежнему обрабатывает одну за такт
}
Check("сброс нагрузки при очереди 50: очередь не растёт, ожидание ≤ 500 мс",
    maxBacklog == 50 && backlog * 10 <= 500, $"пик очереди {maxBacklog}, ожидание {backlog * 10} мс");
Check("плата за сброс — 51 отказ из 600 (8,5%)",
    rejected == 51 && arrived == 600, $"{rejected} отказов из {arrived}");

await gateway.StopAsync();                                                         // останавливаем хосты
await orders.StopAsync();                                                          // заказы
await inventory.StopAsync();                                                       // склад
await payments.StopAsync();                                                        // платежи

Console.WriteLine($"Проверок: {checks}, расхождений: {failures}");                  // итог прогона
return failures == 0 ? 0 : 1;                                                      // код возврата

