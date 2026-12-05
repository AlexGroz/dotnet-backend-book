// Стенд главы 34 «Сквозной разбор: высоконагруженный эндпоинт».
// Делает две вещи:
//   1) считает ресурсы формулами (закон Литтла, пул соединений, размер кэша, бюджет задержки);
//   2) поднимает настоящий minimal API на Kestrel с IMemoryCache и «БД»-заглушкой — чтобы цифры
//      «до/после кэша» были измерены, а не придуманы.
// Каждый факт печатается строкой «ok/ПРОВАЛ»; при расхождении процесс завершается кодом 1.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Http;   // нужен для Results.Json в minimal API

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

// ---------- 1. Закон Литтла: сколько запросов одновременно «в полёте» ----------
// L = λ × W, где λ — запросов в секунду, W — время ответа в секундах, L — сколько запросов
// одновременно обрабатывается. Из этого числа вытекают и потоки, и соединения, и размеры пулов.
Console.WriteLine("== 1. Закон Литтла: L = λ × W ==");
double InFlight(double rps, double latencyMs) => rps * latencyMs / 1000.0;   // миллисекунды → секунды внутри

Check("500 RPS × 40 мс = 20 запросов в полёте",
    Math.Abs(InFlight(500, 40) - 20) < 1e-9, InFlight(500, 40).ToString("0.##"));      // 500 × 0,04
Check("500 RPS × 100 мс = 50 запросов в полёте",
    Math.Abs(InFlight(500, 100) - 50) < 1e-9, InFlight(500, 100).ToString("0.##"));    // 500 × 0,1
Check("2000 RPS × 5 мс = 10 запросов в полёте",
    Math.Abs(InFlight(2000, 5) - 10) < 1e-9, InFlight(2000, 5).ToString("0.##"));      // 2000 × 0,005
// Обратный ход той же формулы: знаем L и λ — получаем время ответа
double LatencyMs(double inFlight, double rps) => inFlight / rps * 1000.0;    // секунды → миллисекунды
Check("20 в полёте при 300 RPS = 66,7 мс на запрос",
    Math.Abs(LatencyMs(20, 300) - 66.6667) < 0.001, LatencyMs(20, 300).ToString("0.0"));   // 20 / 300 × 1000

// ---------- 2. Пул соединений к БД: он тоже считается, а не «на глаз» ----------
// Каждый запрос держит соединение ровно W_бд секунд, значит одновременно нужно λ × W_бд соединений.
Console.WriteLine("\n== 2. Пул соединений к БД ==");
double PoolNeeded(double rps, double dbMs) => rps * dbMs / 1000.0;           // сколько соединений занято в пике

Check("500 RPS при 10 мс в БД — нужно 5 соединений",
    Math.Ceiling(PoolNeeded(500, 10)) == 5, Math.Ceiling(PoolNeeded(500, 10)).ToString("0"));   // 500 × 0,01
// Кэш снял 90 % чтений: до БД доходит 50 RPS вместо 500 — соединений нужно в 10 раз меньше
Check("с кэшем (90 % попаданий) хватает 1 соединения",
    Math.Ceiling(PoolNeeded(500 * 0.1, 10)) == 1, Math.Ceiling(PoolNeeded(500 * 0.1, 10)).ToString("0"));

// ---------- 3. Размер кэша и ставка попаданий ----------
// Кэш считается так же: число записей × средний размер записи.
Console.WriteLine("\n== 3. Размер кэша ==");
long CacheBytes(int entries, int bytesPerEntry) => (long)entries * bytesPerEntry;   // без заголовков объектов
var cacheBytes = CacheBytes(100_000, 600);                                   // 100 000 горячих заказов по ~600 Б

Check("100 000 записей × 600 Б = 60 000 000 байт", cacheBytes == 60_000_000, cacheBytes.ToString("N0"));
Check("это ≈ 57 МиБ", cacheBytes / 1024 / 1024 == 57, (cacheBytes / 1024 / 1024) + " МиБ");
// Сколько запросов дойдёт до БД при разной ставке попаданий
double DbRps(double rps, double hitRatio) => rps * (1 - hitRatio);           // промахи = доля без попадания
Check("90 % попаданий при 500 RPS = 50 RPS на БД", Math.Abs(DbRps(500, 0.9) - 50) < 1e-9, DbRps(500, 0.9).ToString("0"));
Check("95 % попаданий при 500 RPS = 25 RPS на БД", Math.Abs(DbRps(500, 0.95) - 25) < 1e-9, DbRps(500, 0.95).ToString("0"));

// ---------- 4. Бюджет задержки: сумма стадий, а не «примерно быстро» ----------
// p95 всего запроса складывается из p95 стадий — это и есть бюджет, который делим между командами.
Console.WriteLine("\n== 4. Бюджет задержки (p95 по стадиям) ==");
var stages = new (string Name, double P95Ms)[]                              // стадии одного запроса
{
    ("сеть до сервиса", 10),                                               // клиент → балансировщик → сервис
    ("middleware и маршрутизация", 1),                                      // конвейер ASP.NET Core
    ("БД", 20),                                                             // единственный поход в БД
    ("сериализация JSON", 4),                                               // запись ответа
};
var budget = stages.Sum(s => s.P95Ms);                                      // сумма p95 всех стадий
Check("сумма стадий = 35 мс", Math.Abs(budget - 35) < 1e-9,
    string.Join(" + ", stages.Select(s => s.P95Ms)) + " = " + budget);
// Сравнение с целью из постановки задачи: 100 мс на p95 — запас 65 мс на всё непредвиденное
Check("при цели 100 мс остаётся запас 65 мс", 100 - budget == 65, (100 - budget).ToString("0"));

// ---------- 5. Ёмкость инстанса и число реплик ----------
// Пропускная способность = параллелизм / время ответа; реплики = ceil(нагрузка / ёмкость).
Console.WriteLine("\n== 5. Ёмкость одного инстанса и число реплик ==");
double CapacityRps(double concurrency, double latencyMs) => concurrency / (latencyMs / 1000.0);   // L / W
Check("100 одновременных × 40 мс = 2500 RPS на инстанс",
    Math.Abs(CapacityRps(100, 40) - 2500) < 1e-9, CapacityRps(100, 40).ToString("0"));
// Нагрузка 5000 RPS и запас 30 % (выкатка, отказ одной реплики): ceil(5000 × 1,3 / 2500) = 3
var replicas = (int)Math.Ceiling(5000 * 1.3 / CapacityRps(100, 40));
Check("5000 RPS с запасом 30 % = 3 реплики", replicas == 3, replicas + " реплики");


// ---------- 6. Настоящий Kestrel: тот же эндпоинт с кэшем и без ----------
Console.WriteLine("\n== 6. Настоящий эндпоинт на Kestrel ==");

// «БД» с задержкой 2 мс: 200 запросов без кэша — это 400 мс работы, с кэшем — всего 20 мс
var db = new FakeDb(count: 1000, latencyMs: 2);                           // 1000 заказов, 2 мс на чтение
var builder = WebApplication.CreateBuilder();                             // обычное приложение ASP.NET Core
builder.Logging.ClearProviders();                                         // без логов: они смешаются с отчётом
builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));   // порт 0 — свободный от ОС
builder.Services.AddMemoryCache();                                        // IMemoryCache из коробки
builder.Services.AddSingleton(db);                                        // одна «БД» на всё приложение

var app = builder.Build();                                                // собираем приложение
app.MapGet("/orders/{id:int}", async (int id) => Results.Json(await db.GetAsync(id)));   // без кэша: всегда в БД
app.MapGet("/cached/orders/{id:int}", async (int id, IMemoryCache cache) =>              // с кэшем
    Results.Json(await cache.GetOrCreateAsync("order:" + id, _ => db.GetAsync(id))));    // промах → в БД

// Замок на каждый ключ: пока один запрос грузит заказ, остальные ждут — cache stampede не случится
var gates = new ConcurrentDictionary<string, SemaphoreSlim>();
app.MapGet("/locked/orders/{id:int}", async (int id, IMemoryCache cache) =>
{
    var key = "locked:" + id;                                              // ключ кэша для этого заказа
    if (cache.TryGetValue(key, out Order? hit)) return Results.Json(hit);   // попадание — отвечаем сразу
    var gate = gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));           // ровно один «загрузчик» на ключ
    await gate.WaitAsync();                                                 // остальные встают в очередь
    try
    {
        if (cache.TryGetValue(key, out hit)) return Results.Json(hit);      // второй раз: первый уже положил
        var order = await db.GetAsync(id);                                  // в БД сходил ровно один
        cache.Set(key, order, TimeSpan.FromMinutes(5));                     // кладём в кэш на 5 минут
        return Results.Json(order);                                         // отдаём загруженное
    }
    finally { gate.Release(); }                                             // отпускаем очередь всегда
});

await app.StartAsync();                                                     // старт: порт слушает
var address = app.Services.GetRequiredService<IServer>()                    // сам сервер
    .Features.Get<IServerAddressesFeature>()!                               // его адреса
    .Addresses.First();                                                     // единственный — loopback
using var http = new HttpClient { BaseAddress = new Uri(address) };         // клиент к нашему же серверу

// Прогрев: первый запрос включает маршрутизацию, JIT и прочий разовый оверхед
await http.GetStringAsync("/orders/1");                                     // не замеряем, просто «разогрелись»

// 200 запросов по 10 разным id: без кэша каждое чтение — поход в БД
var callsBefore = db.Calls;                                                 // снимок счётчика до прогона
var sw = Stopwatch.StartNew();                                              // таймер «без кэша»
for (var i = 0; i < 200; i++) await http.GetStringAsync("/orders/" + (i % 10 + 1));   // 10 id, 20 повторов
sw.Stop();                                                                  // таймер остановлен
var plainCalls = db.Calls - callsBefore;                                    // сколько стоил прогон без кэша
var plainMs = sw.ElapsedMilliseconds;                                       // и сколько он занял
Console.WriteLine($"без кэша: {plainMs} мс, обращений к БД: {plainCalls}");
Check("без кэша 200 запросов = 200 обращений к БД", plainCalls == 200, plainCalls.ToString());
// Те же 200 запросов к кэширующему эндпоинту: промахов ровно 10 — по числу уникальных id
callsBefore = db.Calls;                                                     // снимок счётчика
sw.Restart();                                                               // таймер «с кэшем»
for (var i = 0; i < 200; i++) await http.GetStringAsync("/cached/orders/" + (i % 10 + 1));   // те же 10 id
sw.Stop();                                                                  // таймер остановлен
var cachedCalls = db.Calls - callsBefore;                                   // обращения к БД с кэшем
var cachedMs = sw.ElapsedMilliseconds;                                      // время с кэшем
var hits = 200 - cachedCalls;                                               // попадания = запросы минус промахи
Console.WriteLine($"с кэшем: {cachedMs} мс, обращений к БД: {cachedCalls}, попаданий: {hits}");
Check("с кэшем 200 запросов = 10 обращений к БД", cachedCalls == 10, cachedCalls.ToString());
Check("попаданий 190 из 200", hits == 190, hits.ToString());
Check("с кэшем быстрее, чем без кэша", cachedMs < plainMs, $"{cachedMs} мс против {plainMs} мс");

// Повторный прогон: всё уже в кэше — в БД не идём вообще
callsBefore = db.Calls;                                                     // снимок счётчика
for (var i = 0; i < 200; i++) await http.GetStringAsync("/cached/orders/" + (i % 10 + 1));   // третий прогон
Check("повтор целиком из кэша: 0 обращений к БД", db.Calls - callsBefore == 0, (db.Calls - callsBefore).ToString());

// ---------- 7. Что именно лежит в кэше ----------
// IMemoryCache хранит ссылку на объект, а не копию: два чтения дают один и тот же экземпляр.
Console.WriteLine("\n== 7. Что именно лежит в кэше ==");
var cache = app.Services.GetRequiredService<IMemoryCache>();                 // тот же кэш, что у эндпоинта
var first = cache.Get<Order>("order:5");                                     // достаём заказ 5
var second = cache.Get<Order>("order:5");                                    // и ещё раз
Check("дважды из кэша — один и тот же экземпляр", ReferenceEquals(first, second),
    "ReferenceEquals = " + ReferenceEquals(first, second));
Check("в кэше лежит заказ 5", first is not null && first.Id == 5, "Id = " + first?.Id);

// ---------- 8. Cache stampede: 20 одновременных промахов по одному ключу ----------
// Ключа 777 в кэше нет, 20 запросов стартуют одновременно. С замком в БД уходит ровно один.
Console.WriteLine("\n== 8. Стампедо по одному ключу ==");
callsBefore = db.Calls;                                                      // снимок счётчика
var burst = Enumerable.Range(0, 20)                                          // 20 одновременных запросов
    .Select(_ => http.GetStringAsync("/locked/orders/777"))                  // все про один и тот же заказ
    .ToArray();                                                              // стартуют сразу, без ожидания
var bodies = await Task.WhenAll(burst);                                      // ждём все 20 ответов
var stampedeCalls = db.Calls - callsBefore;                                  // сколько раз сходили в БД
Check("20 параллельных промахов = 1 обращение к БД", stampedeCalls == 1, stampedeCalls.ToString());
Check("все 20 ответов одинаковые", bodies.Distinct().Count() == 1, bodies.Distinct().Count() + " вариант(ов) тела");

// Для сравнения: тот же штурм по эндпоинту без замка — GetOrCreateAsync промахи не сериализует
callsBefore = db.Calls;                                                      // снимок счётчика
var burst2 = Enumerable.Range(0, 20).Select(_ => http.GetStringAsync("/cached/orders/888")).ToArray();   // 20 запросов
await Task.WhenAll(burst2);                                                  // ждём все
Console.WriteLine($"без замка: обращений к БД {db.Calls - callsBefore} (может быть больше одного — это и есть стампедо)");

// Итог: код возврата 0 — все проверки сошлись, 1 — есть расхождения
Console.WriteLine();
Console.WriteLine($"Проверок: {checks}, расхождений: {failures}");
return failures == 0 ? 0 : 1;

// ---------- «База данных»: словарь заказов со счётчиком обращений ----------
// Задержка внутри имитирует сеть + время самого запроса: без неё «до/после кэша» не отличить.
sealed class FakeDb
{
    private readonly Dictionary<int, Order> _orders = new();   // сами заказы: id → заказ
    private readonly int _latencyMs;                           // сколько «длится» запрос в БД
    private int _calls;                                        // сколько раз в БД реально сходили

    public FakeDb(int count, int latencyMs)                    // count заказов, задержка в миллисекундах
    {
        _latencyMs = latencyMs;                                // запоминаем задержку
        for (var id = 1; id <= count; id++)                    // создаём заказы с id от 1 до count
            _orders[id] = new Order(id, id * 10m, "new");      // сумма = id × 10, статус фиксированный
    }

    public int Calls => Volatile.Read(ref _calls);             // прочитать счётчик можно из любого потока

    public async Task<Order> GetAsync(int id, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _calls);                     // обращение к БД состоялось — считаем
        await Task.Delay(_latencyMs, ct);                      // «сеть + запрос» занимают _latencyMs
        return _orders.TryGetValue(id, out var order)          // ищем заказ по идентификатору
            ? order                                            // нашли — отдаём
            : throw new KeyNotFoundException($"заказа {id} нет");   // не нашли — честное исключение
    }
}

// Заказ — ровно то, что уходит клиенту в JSON
public record Order(int Id, decimal Total, string Status);
