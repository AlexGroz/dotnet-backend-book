// Стенд главы 11 «Выкатка без простоя и миграции данных».
//
// Вопросы, на которые отвечает прогон (а не память):
//   1. Expand-Contract: что переживает старая версия кода после добавления колонки и после её удаления.
//   2. Blue-Green: переключение трафика одним указателем и откат назад.
//   3. Rolling update: замена инстансов по одному с дренажом и readiness — сколько ошибок видит трафик.
//   4. Наивный round-robin без readiness: что он получает от уже остановленного инстанса.
//   5. Сообщение из очереди, когда потребитель останавливается: подтверждено или вернётся повторно.

using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

var failures = 0;                                                                  // счётчик расхождений
var checks = 0;                                                                    // счётчик проверок

void Check(string name, bool ok, string details)                                   // печать одной проверки
{
    Console.WriteLine((ok ? "ok    " : "ПРОВАЛ") + " | " + name + " | " + details); // строка результата
    checks++;                                                                      // ещё одна проверка
    if (!ok) failures++;                                                           // расхождение запоминаем
}

// --- A. Expand-Contract: одна схема, две версии кода ---
using var db = new SqliteConnection("Data Source=:memory:");                       // база в памяти
db.Open();                                                                         // открыли соединение

void Exec(string sql)                                                              // выполнить команду
{
    using var cmd = db.CreateCommand();                                            // команда на этом соединении
    cmd.CommandText = sql;                                                         // текст команды
    cmd.ExecuteNonQuery();                                                         // выполнили
}

long Scalar(string sql)                                                            // вернуть единственное число
{
    using var cmd = db.CreateCommand();                                            // команда
    cmd.CommandText = sql;                                                         // текст
    return Convert.ToInt64(cmd.ExecuteScalar());                                   // результат
}

Exec("CREATE TABLE orders(id INTEGER PRIMARY KEY, amount INTEGER NOT NULL)");      // схема v1
Exec("INSERT INTO orders(id, amount) VALUES (1, 100)");                            // старая запись
Check("старая схема: старый код читает amount",
    Scalar("SELECT amount FROM orders WHERE id = 1") == 100, "amount = 100");

Exec("ALTER TABLE orders ADD COLUMN total_amount INTEGER NULL");                   // шаг 1: Expand — новая колонка
Exec("INSERT INTO orders(id, amount) VALUES (2, 200)");                            // старый код пишет по-старому
Check("после expand старый INSERT работает (новая колонка NULL)",
    Scalar("SELECT count(*) FROM orders WHERE id = 2 AND total_amount IS NULL") == 1,
    "id=2 вставлен, total_amount = NULL");
Check("после expand старый SELECT работает",
    Scalar("SELECT amount FROM orders WHERE id = 1") == 100, "amount = 100");

Exec("INSERT INTO orders(id, amount, total_amount) VALUES (3, 300, 300)");         // новая версия пишет обе колонки
Check("новый код с dual write виден старому читателю",
    Scalar("SELECT amount FROM orders WHERE id = 3") == 300, "старый SELECT: amount = 300");

Exec("UPDATE orders SET total_amount = amount WHERE total_amount IS NULL");         // бэкфилл старых строк
Check("после бэкфилла в total_amount нет пустых и сумма совпадает",
    Scalar("SELECT count(*) FROM orders WHERE total_amount IS NULL") == 0
    && Scalar("SELECT sum(total_amount) FROM orders") == 600, "NULL нет, сумма 600");

Exec("ALTER TABLE orders DROP COLUMN amount");                                     // шаг 2: Contract — удалили старую колонку
var oldError = "";                                                                 // чем ответит старый код
try
{
    Scalar("SELECT amount FROM orders WHERE id = 1");                              // старый SELECT после Contract
}
catch (Exception ex)
{
    oldError = ex.Message;                                                         // ожидаем «no such column»
}
Check("после contract старый SELECT падает", oldError.Contains("no such column", StringComparison.OrdinalIgnoreCase), oldError);
Check("новый код после contract работает",
    Scalar("SELECT sum(total_amount) FROM orders") == 600, "сумма 600");

// --- общее для выкатки: инстанс сервиса и роутер с проверкой готовности ---
async Task<Instance> StartAsync(string version)                                     // поднять инстанс сервиса
{
    var draining = false;                                                          // идёт ли дренаж
    var builder = WebApplication.CreateBuilder();                                  // свой хост на свободном порту
    builder.WebHost.UseUrls("http://127.0.0.1:0");                                 // порт выберет ОС
    builder.Logging.ClearProviders();                                              // логи хостов не нужны
    var app = builder.Build();                                                     // собрали приложение
    app.MapGet("/work", async () =>                                                // «работа» сервиса
    {
        await Task.Delay(30);                                                      // 30 мс полезной работы (есть время на дренаж)
        return Results.Text(version);                                              // отвечаем версией
    });
    app.MapGet("/ready", () => draining ? Results.StatusCode(503) : Results.Text("ready"));   // readiness: 503 во время дренажа
    app.MapPost("/drain", () =>                                                    // команда «начинаем дренаж»
    {
        draining = true;                                                           // readiness с этого момента 503
        return Results.Ok();                                                       // подтвердили
    });
    await app.StartAsync();                                                        // запустили Kestrel
    return new Instance(app.Urls.First(), version, app);                           // вернули описание инстанса
}

using var http = new HttpClient();                                                 // клиент для проверок

// --- B. Blue-Green: переключаем указатель целиком ---
var blue = await StartAsync("v1");                                                 // синий — старая версия
var green = await StartAsync("v2");                                                // зелёный — новая версия

async Task<(int Errors, List<string> Versions)> AskAsync(Instance target, int count)   // count запросов в один инстанс
{
    var versions = new List<string>();                                             // версии в ответах
    var errors = 0;                                                                // ошибки
    for (var i = 0; i < count; i++)                                                // count раз подряд
    {
        try
        {
            using var resp = await http.GetAsync(target.Url + "/work");            // запрос в инстанс
            if (resp.IsSuccessStatusCode) versions.Add(await resp.Content.ReadAsStringAsync());   // версия в ответе
            else errors++;                                                         // не 200
        }
        catch (HttpRequestException) { errors++; }                                 // не достучались
    }
    return (errors, versions);                                                     // итог
}

var current = blue;                                                                // куда сейчас идёт трафик
var before = await AskAsync(current, 20);                                          // 20 запросов до переключения
Check("Blue-Green: до переключения все ответы — v1",
    before.Errors == 0 && before.Versions.All(v => v == "v1"), $"ошибок {before.Errors}, v1 {before.Versions.Count(v => v == "v1")} из {before.Versions.Count}");
current = green;                                                                   // переключили трафик одним указателем
var after = await AskAsync(current, 20);                                           // 20 запросов после
Check("Blue-Green: после переключения все ответы — v2",
    after.Errors == 0 && after.Versions.All(v => v == "v2"), $"ошибок {after.Errors}, v2 {after.Versions.Count(v => v == "v2")} из {after.Versions.Count}");
current = blue;                                                                    // откат — тем же указателем
var back = await AskAsync(current, 20);                                            // снова синий
Check("Blue-Green: откат возвращает v1 без ошибок", back.Errors == 0 && back.Versions.All(v => v == "v1"), $"ошибок {back.Errors}");
await green.App.StopAsync();                                                       // зелёный выключаем
await blue.App.StopAsync();                                                        // и синий


// --- C. Rolling update: по одному инстансу, с дренажом и readiness ---
var router = new Router();                                                         // роутер, который спрашивает readiness
router.Add(await StartAsync("v1"));                                                // инстанс 1 — старая версия
router.Add(await StartAsync("v1"));                                                // инстанс 2 — старая версия
var trafficErrors = new ConcurrentBag<string>();                                   // ошибки, которые увидел трафик
var trafficVersions = new ConcurrentBag<string>();                                 // версии, отвечавшие на запросы
using var trafficCts = new CancellationTokenSource();                              // остановка генератора трафика
var traffic = Task.Run(async () =>                                                 // фоновый «пользовательский» трафик
{
    using var client = new HttpClient();                                           // свой клиент
    while (!trafficCts.IsCancellationRequested)                                    // пока не попросили остановиться
    {
        var (version, error) = await router.GetAsync(client);                      // запрос через роутер (с readiness)
        if (error is null) trafficVersions.Add(version ?? "");                     // записали версию
        else trafficErrors.Add(error);                                             // или ошибку
        await Task.Delay(20);                                                      // ~50 запросов в секунду
    }
});
await Task.Delay(300);                                                             // трафик поработал на v1
for (var i = 0; i < 2; i++)                                                        // заменяем инстансы по одному
{
    var old = router.Snapshot()[i];                                                // кого меняем
    using (await http.PostAsync(old.Url + "/drain", null)) { }                     // 1) «начинаем дренаж»: readiness → 503
    await Task.Delay(150);                                                         // 2) роутер перестал выбирать этот инстанс
    await old.App.StopAsync();                                                     // 3) штатная остановка: начатые /work доигрываются
    router.Replace(i, await StartAsync("v2"));                                     // 4) новый инстанс новой версии
    await Task.Delay(150);                                                         // дали трафику пойти в новый
}
await Task.Delay(300);                                                             // трафик на двух v2
trafficCts.Cancel();                                                               // остановили генератор
await traffic;                                                                     // дождались его
Check("rolling update: трафик не увидел ни одной ошибки",
    trafficErrors.IsEmpty, $"ошибок {trafficErrors.Count}: {string.Join(", ", trafficErrors.Distinct().Take(3))}");
Check("во время выкатки трафик обслуживали обе версии",
    trafficVersions.Contains("v1") && trafficVersions.Contains("v2"),
    $"v1: {trafficVersions.Count(v => v == "v1")}, v2: {trafficVersions.Count(v => v == "v2")}");

// --- D. Наивный round-robin без readiness ---
var alive = router.Snapshot()[0];                                                  // живой инстанс v2
var dead = router.Snapshot()[1];                                                   // этот сейчас погасим
await dead.App.StopAsync();                                                        // погасили, но из «наивного» списка не убрали
var naiveList = new[] { dead.Url, alive.Url };                                     // наивный список из двух
var naiveErrors = 0;                                                               // сколько ошибок
for (var k = 0; k < 10; k++)                                                       // десять запросов по кругу
{
    try
    {
        using var resp = await http.GetAsync(naiveList[k % 2] + "/work");          // без проверки готовности
        if (!resp.IsSuccessStatusCode) naiveErrors++;                              // не 200
    }
    catch (HttpRequestException) { naiveErrors++; }                                // адрес мёртв
}
Check("наивный round-robin без readiness: половина запросов — ошибки", naiveErrors == 5, $"{naiveErrors} ошибок из 10");
await alive.App.StopAsync();                                                       // последний инстанс


// --- E. Сообщение из очереди при остановке потребителя ---
var broker = new Broker();                                                         // «брокер» в памяти: очередь + подтверждения
for (var i = 1; i <= 5; i++) broker.Publish(i);                                    // пять сообщений
var consumer = new Consumer(broker);                                               // потребитель: взял → обработал → подтвердил
using var stopCts = new CancellationTokenSource();                                 // просьба остановиться (SIGTERM)
var run = consumer.RunAsync(stopCts.Token);                                        // запустили цикл
await Task.Delay(120);                                                             // он в середине очередного сообщения
stopCts.Cancel();                                                                  // просим остановиться
await run;                                                                         // ждём штатного выхода
Check("остановка потребителя: в полёте не осталось неподтверждённых",
    broker.Unacked.Count == 0 && broker.Acked.Count >= 1, $"подтверждено {broker.Acked.Count}, неподтверждённых {broker.Unacked.Count}");
Check("остановка потребителя: необработанное осталось в очереди",
    broker.ReadyCount == 5 - broker.Acked.Count, $"в очереди {broker.ReadyCount}, подтверждено {broker.Acked.Count}");
var consumer2 = new Consumer(broker);                                              // второй запуск после «релиза»
await consumer2.RunAsync(CancellationToken.None, stopWhenEmpty: true);             // доработал остаток очереди
Check("второй запуск потребителя доработал очередь без повторов",
    broker.Acked.Count == 5 && broker.Redelivered == 0, $"подтверждено {broker.Acked.Count} из 5, повторов {broker.Redelivered}");

var abrupt = new Broker();                                                         // второй прогон: аварийная смерть
for (var i = 1; i <= 3; i++) abrupt.Publish(i);                                    // три сообщения
_ = abrupt.Take();                                                                 // потребитель взял сообщение…
abrupt.RequeueUnacked();                                                           // …и умер, не подтвердив: брокер вернул его в очередь
Check("аварийная смерть потребителя: сообщение вернулось повторно", abrupt.Redelivered == 1,
    $"повторов {abrupt.Redelivered}, в очереди {abrupt.ReadyCount}");

Console.WriteLine($"Проверок: {checks}, расхождений: {failures}");                  // итог прогона
return failures == 0 ? 0 : 1;                                                      // код возврата


sealed class Instance(string url, string version, WebApplication app)              // инстанс сервиса
{
    public string Url { get; } = url;                                              // адрес Kestrel
    public string Version { get; } = version;                                      // версия кода в этом инстансе
    public WebApplication App { get; } = app;                                      // сам хост
}

sealed class Router                                                                 // роутер: спрашивает readiness и выбирает живой инстанс
{
    private readonly List<Instance> _instances = new();                            // список инстансов сервиса
    private int _next;                                                             // указатель round-robin

    public Instance[] Snapshot()                                                   // снимок списка под замком
    {
        lock (_instances) return _instances.ToArray();                             // трафик не должен видеть полузамену
    }

    public void Add(Instance instance)                                             // добавить инстанс
    {
        lock (_instances) _instances.Add(instance);                                // в конец списка
    }

    public void Replace(int index, Instance instance)                              // заменить инстанс по номеру
    {
        lock (_instances) _instances[index] = instance;                            // новый вместо старого
    }

    public async Task<(string? Version, string? Error)> GetAsync(HttpClient client)   // один запрос через роутер
    {
        var all = Snapshot();                                                      // кто сейчас в списке
        for (var attempt = 0; attempt < all.Length; attempt++)                     // пробуем по очереди
        {
            var index = Math.Abs(Interlocked.Increment(ref _next)) % all.Length;   // следующий по кругу
            var instance = all[index];                                             // кандидат
            try
            {
                using var ready = await client.GetAsync(instance.Url + "/ready");  // сначала спрашиваем готовность
                if (!ready.IsSuccessStatusCode) continue;                          // 503 — не берём
            }
            catch (HttpRequestException)
            {
                continue;                                                          // инстанс не отвечает — пропускаем
            }
            try
            {
                using var work = await client.GetAsync(instance.Url + "/work");    // рабочий запрос
                return work.IsSuccessStatusCode                                    // 200 — вернули версию
                    ? (await work.Content.ReadAsStringAsync(), null)               // тело ответа
                    : (null, "статус " + (int)work.StatusCode);                    // иначе ошибка
            }
            catch (HttpRequestException ex)
            {
                return (null, ex.GetType().Name);                                  // инстанс умер — ошибка
            }
        }
        return (null, "нет готовых инстансов");                                    // все не готовы — ошибка
    }
}


sealed class Broker                                                                // «брокер» в памяти: очередь + подтверждения
{
    private readonly Queue<int> _ready = new();                                    // готовые к выдаче
    private readonly List<int> _unacked = new();                                   // взятые, но не подтверждённые
    public List<int> Acked { get; } = new();                                       // подтверждённые сообщения
    public int Redelivered { get; private set; }                                   // сколько раз сообщение вернулось
    public int ReadyCount => _ready.Count;                                         // сколько ждёт в очереди
    public List<int> Unacked => _unacked;                                          // сообщения «в полёте»
    public void Publish(int id) => _ready.Enqueue(id);                             // публикация сообщения
    public int? Take()                                                             // взять сообщение
    {
        if (_ready.Count == 0) return null;                                        // очередь пуста
        var id = _ready.Dequeue();                                                 // берём первое
        _unacked.Add(id);                                                          // оно теперь в полёте
        return id;                                                                 // отдали потребителю
    }
    public void Ack(int id)                                                        // подтверждение
    {
        if (_unacked.Remove(id)) Acked.Add(id);                                    // сняли с полёта и запомнили
    }
    public void RequeueUnacked()                                                   // брокер вернул неподтверждённое в очередь
    {
        foreach (var id in _unacked)                                               // каждое «зависшее»
        {
            _ready.Enqueue(id);                                                    // обратно в очередь
            Redelivered++;                                                         // считаем повтор
        }
        _unacked.Clear();                                                          // полёт очистили
    }
}

sealed class Consumer(Broker broker)                                               // потребитель: взял → обработал → подтвердил
{
    public async Task RunAsync(CancellationToken ct, bool stopWhenEmpty = false)   // цикл до отмены (или до пустой очереди)
    {
        while (!ct.IsCancellationRequested)                                        // пока не просили остановиться
        {
            var id = broker.Take();                                                // взяли сообщение
            if (id is null)                                                        // очередь пуста
            {
                if (stopWhenEmpty) return;                                         // второй запуск: выходим
                await Task.Delay(5);                                               // иначе подождали
                continue;                                                          // и снова к очереди
            }
            await Task.Delay(40, CancellationToken.None);                          // обработку не отменяем: начатое доигрывается
            broker.Ack(id.Value);                                                  // подтвердили после обработки
        }
    }
}

