// Стенд главы 4: что делает отказ соседа с нашим сервисом и какие четыре приёма это ограничивают.
// Медленный «сосед» — отдельный хост в том же процессе; клиент — HttpClient с дедлайнами.

using System.Diagnostics;                                       // Stopwatch для замеров
using System.Text.Json;                                         // чтение статистики сервера

var builder = WebApplication.CreateBuilder();                    // хост «соседа»
builder.Logging.SetMinimumLevel(LogLevel.Warning);               // без info-логов в выводе
var app = builder.Build();
app.Urls.Add("http://127.0.0.1:5501");                           // порт «соседа»

var hits = 0;                                                    // сколько запросов реально дошло
var concurrent = 0;                                              // сколько обрабатывается одновременно
var peak = 0;                                                    // пик одновременных
var flakyCount = 0;                                              // номер вызова «нестабильного» эндпоинта

app.MapGet("/slow", async (int ms) =>                            // медленный ответ
{
    Interlocked.Increment(ref hits);                             // запрос дошёл
    var now = Interlocked.Increment(ref concurrent);             // сколько сейчас одновременно
    if (now > peak) peak = now;                                  // запомнили пик
    try
    {
        await Task.Delay(ms);                                    // «работаем» ms миллисекунд
        return Results.Ok("ok");                                 // успешный ответ
    }
    finally
    {
        Interlocked.Decrement(ref concurrent);                   // освободили слот
    }
});

app.MapGet("/flaky", () =>                                       // нестабильный: первые две попытки — 500
{
    Interlocked.Increment(ref hits);                             // запрос дошёл
    var n = Interlocked.Increment(ref flakyCount);               // номер попытки
    return n <= 2 ? Results.StatusCode(500) : Results.Ok("ok");  // третья — успех
});

app.MapGet("/stats", () => Results.Json(new { hits, peak }));    // статистика для проверок
app.MapGet("/reset", () => { peak = 0; return Results.Ok(); });   // сброс пика перед следующей проверкой

await app.StartAsync();                                          // поднимаем «соседа»

var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:5501") };   // клиент
var fails = 0;                                                   // счётчик расхождений
var total = 0;                                                   // счётчик проверок

void Check(string name, bool ok, string got)                     // печать одной проверки
{
    total++;                                                     // ещё одна проверка
    Console.WriteLine((ok ? "ok     | " : "ПРОВАЛ | ") + name + " | " + got);   // строка отчёта
    if (!ok) fails++;                                            // расхождение считаем
}

async Task<(bool Canceled, long Ms)> CallWithDeadline(string url, int deadlineMs)
{
    using var cts = new CancellationTokenSource(deadlineMs);      // дедлайн на вызов
    var sw = Stopwatch.StartNew();                               // начинаем замер
    try
    {
        using var resp = await http.GetAsync(url, cts.Token);     // ждём ответ не дольше дедлайна
        return (false, sw.ElapsedMilliseconds);                   // дошли — не отменено
    }
    catch (OperationCanceledException)                            // дедлайн сработал
    {
        return (true, sw.ElapsedMilliseconds);                    // отменено за столько-то мс
    }
}

// 1) без дедлайна вызов висит столько, сколько молчит сосед
var noDeadline = await CallWithDeadline("/slow?ms=2000", 60_000);   // дедлайн «бесконечный»
Check("без дедлайна ждём соседа целиком", !noDeadline.Canceled && noDeadline.Ms >= 1900,
      $"ждали {noDeadline.Ms} мс");

// 2) с дедлайном вызов обрывается сам
var withDeadline = await CallWithDeadline("/slow?ms=2000", 300);    // дедлайн 300 мс
Check("дедлайн обрывает ожидание", withDeadline.Canceled && withDeadline.Ms < 1000,
      $"отменено через {withDeadline.Ms} мс");

// 3) повтор: две ошибки, успех на третьей попытке
var attempts = 0;                                                   // сколько попыток сделали
for (var i = 1; i <= 5; i++)                                        // максимум пять попыток
{
    attempts = i;                                                   // запомнили номер
    using var resp = await http.GetAsync("/flaky");                 // вызываем «нестабильный»
    if (resp.IsSuccessStatusCode) break;                            // успех — выходим из цикла
}
Check("повтор доводит до успеха", attempts == 3, $"попыток: {attempts}");

// 4) предохранитель: после серии отказов вызов не идёт в сеть вообще
var breaker = new MiniBreaker(failuresBeforeOpen: 3, openMs: 2000);  // откроется после трёх отказов
for (var i = 0; i < 3; i++)                                        // три отказа подряд
{
    var r = await CallWithDeadline("/slow?ms=500", 100);            // каждый раз дедлайн 100 мс
    if (r.Canceled) breaker.Failure();                              // отказ — сообщаем предохранителю
}
var statsBefore = (await Stats(http));                              // статистика до проверки
var openRejected = await CallThroughBreaker(breaker);               // вызов при открытом предохранителе
var statsAfter = (await Stats(http));                                // статистика после
Check("открытый предохранитель не выпускает запрос",
      breaker.IsOpen && openRejected.Rejected && openRejected.Ms < 20 && statsAfter.Hits == statsBefore.Hits,
      $"открыт: {breaker.IsOpen}, отказ за {openRejected.Ms} мс, запросов на сервере: {statsAfter.Hits - statsBefore.Hits}");

// 5) изоляция: не больше N одновременных вызовов к соседу
await Task.Delay(2200);                                              // ждём, пока сервер закончит «брошенные» вызовы (2 с)
await http.GetAsync("/reset");                                       // сбрасываем пик
var slots = new SemaphoreSlim(3);                                    // три слота
var tasks = Enumerable.Range(0, 10).Select(async i =>           // десять параллельных вызовов
{
    await slots.WaitAsync();                                         // берём слот (или ждём)
    try { await http.GetStringAsync($"/slow?ms=200&i={i}"); }      // медленный вызов, i — свой параметр
    finally { slots.Release(); }                                     // возвращаем слот
}).ToArray();
await Task.WhenAll(tasks);                                           // ждём все
var finalStats = await Stats(http);                                  // смотрим пик на сервере
Check("изоляция держит лимит параллелизма", finalStats.Peak <= 3,
      $"пик одновременных на сервере: {finalStats.Peak}, лимит: 3");

await app.StopAsync();                                               // гасим «соседа»
Console.WriteLine($"\nПроверок: {total}, расхождений: {fails}");     // итог
return fails == 0 ? 0 : 1;                                           // код возврата стенда

static async Task<(int Hits, int Peak)> Stats(HttpClient http)        // читаем статистику сервера
{
    var json = await http.GetStringAsync("/stats");                   // JSON со счётчиками
    using var doc = JsonDocument.Parse(json);                         // разбираем
    return (doc.RootElement.GetProperty("hits").GetInt32(),           // всего запросов
            doc.RootElement.GetProperty("peak").GetInt32());          // пик одновременных
}

static Task<(bool Rejected, long Ms)> CallThroughBreaker(MiniBreaker breaker)   // вызов через предохранитель
{
    var sw = Stopwatch.StartNew();                                     // начинаем замер
    if (breaker.IsOpen) return Task.FromResult((true, sw.ElapsedMilliseconds));   // открыт — в сеть не идём
    return Task.FromResult((false, sw.ElapsedMilliseconds));           // закрыт — пошли бы в сеть
}

// предохранитель: считает отказы и «открывается» на время
sealed class MiniBreaker(int failuresBeforeOpen, int openMs)
{
    int _failures;                                                    // отказов подряд
    long _openUntil;                                                  // до какого момента открыт

    public bool IsOpen => Environment.TickCount64 < _openUntil;       // открыт, пока не истекло время

    public void Failure()                                             // сообщили об отказе
    {
        if (++_failures >= failuresBeforeOpen)                        // набралось достаточно отказов
        {
            _openUntil = Environment.TickCount64 + openMs;            // открываем на openMs
            _failures = 0;                                            // счётчик сбрасываем
        }
    }
}
