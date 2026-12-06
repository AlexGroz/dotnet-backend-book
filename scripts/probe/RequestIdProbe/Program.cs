// Стенд главы 21 «Логирование и наблюдаемость».
// Отвечает на вопрос: X-Request-Id — это стандарт, который ASP.NET Core ставит сам,
// или имя, которое выбирает команда? Проверяем на живом Kestrel двумя ветками конвейера:
// /plain — без нашего кода, /echo — с middleware корреляции, как в главе.
using Microsoft.AspNetCore.Builder;              // WebApplication, Map, Use, Run
using Microsoft.AspNetCore.Hosting;              // UseUrls
using Microsoft.AspNetCore.Hosting.Server;       // IServer — чтобы узнать фактический порт
using Microsoft.AspNetCore.Hosting.Server.Features;   // IServerAddressesFeature
using Microsoft.Extensions.DependencyInjection;  // GetRequiredService
using System.Diagnostics;                     // Activity, ActivityIdFormat
using Microsoft.Extensions.Logging;              // ClearProviders: логи сервера в стенде не нужны

var failures = 0;                                // счётчик расхождений: упадёт в exit code 1
var total = 0;                                   // сколько проверок выполнено

// Печать одной проверки: что проверяли, совпало ли, что получилось
void Check(string name, bool ok, string details)
{
    Console.WriteLine((ok ? "ok    " : "ПРОВАЛ") + " | " + name + " | " + details);   // строка результата
    total++;                                     // считаем выполненные проверки
    if (!ok) failures++;                         // расхождение копим
}

var builder = WebApplication.CreateBuilder();     // обычный хост ASP.NET Core
builder.Logging.ClearProviders();                 // выключаем логи Kestrel, чтобы вывод был чистым
builder.WebHost.UseUrls("http://127.0.0.1:0");    // порт 0 — ОС выдаст свободный
var app = builder.Build();                        // приложение с пустым конвейером

// Ветка 1: ничего не добавляем — отдаём то, что даёт платформа
app.Map("/plain", b => b.Run(async ctx =>
    await ctx.Response.WriteAsync(ctx.TraceIdentifier)));   // TraceIdentifier — свойство HttpContext

// Ветка 2: middleware корреляции из главы — читает заголовок или генерирует свой
app.Map("/echo", b =>
{
    b.Use(async (ctx, next) =>                    // middleware выполняется до и после обработчика
    {
        var requestId = ctx.Request.Headers["X-Request-Id"].FirstOrDefault()   // что прислал клиент
                        ?? ctx.TraceIdentifier;    // если не прислал — берём идентификатор платформы
        ctx.Response.Headers["X-Request-Id"] = requestId;   // возвращаем клиенту для поддержки
        await next();                             // передаём управление дальше по конвейеру
    });
    b.Run(async ctx => await ctx.Response.WriteAsync("ok"));   // сам обработчик: тело ответа
});

// Ветка 3: показать, какие заголовки пришли от клиента, — нужна для проверки traceparent
app.Map("/headers", b => b.Run(async ctx =>
    await ctx.Response.WriteAsync(
        ctx.Request.Headers.TryGetValue("traceparent", out var tp) ? tp.ToString() : "none")));   // заголовок или none

await app.StartAsync();                           // поднимаем Kestrel на выданном порту

// Узнаём фактический адрес: порт 0 означает «любой свободный», значение знает только сервер
var address = app.Services.GetRequiredService<IServer>().Features
    .Get<IServerAddressesFeature>()!.Addresses.First();
using var http = new HttpClient { BaseAddress = new Uri(address) };   // клиент к своему же серверу

Console.WriteLine("== 1. Что даёт сама платформа ==");
var first = await http.GetStringAsync("/plain");                       // первый запрос без наших заголовков
var second = await http.GetStringAsync("/plain");                      // второй такой же запрос
Check("TraceIdentifier не пустой", first.Length > 0, "длина: " + first.Length);
Check("у двух запросов разные TraceIdentifier", first != second, first + " и " + second);

var plain = await http.GetAsync("/plain");                             // смотрим и тело, и заголовки
Check("по умолчанию X-Request-Id не возвращается",
    !plain.Headers.Contains("X-Request-Id") && !plain.Content.Headers.Contains("X-Request-Id"),
    "заголовки ответа: " + string.Join(", ", plain.Headers.Select(h => h.Key)));

Console.WriteLine("== 2. Что делает наш middleware ==");
using var withHeader = new HttpRequestMessage(HttpMethod.Get, "/echo");   // запрос с входящим id
withHeader.Headers.Add("X-Request-Id", "abc-123");                      // имитируем клиента или прокси
var echoed = await http.SendAsync(withHeader);                          // отправляем
Check("присланный X-Request-Id возвращается тем же",
    echoed.Headers.TryGetValues("X-Request-Id", out var values) && values.First() == "abc-123",
    "ответ: " + echoed.Headers.GetValues("X-Request-Id").FirstOrDefault());

var generated = await http.GetAsync("/echo");                           // запрос без входящего id
Check("без входящего заголовка middleware подставляет свой",
    generated.Headers.TryGetValues("X-Request-Id", out var gen) && gen.First().Length > 0,
    "ответ: " + (generated.Headers.TryGetValues("X-Request-Id", out var g) ? g.First() : "нет заголовка"));

Console.WriteLine("== 3. Стандарт распределённой трассировки: traceparent ==");
using var activity = new Activity("probe-span").SetIdFormat(ActivityIdFormat.W3C).Start();   // W3C-формат id
var traceparent = await http.GetStringAsync("/headers");                // что реально пришло на сервер
Check("HttpClient сам добавляет заголовок traceparent", traceparent != "none", "пришло: " + traceparent);
Check("trace-id в traceparent совпадает с Activity.TraceId",
    traceparent.StartsWith("00-" + activity.TraceId.ToHexString()), "TraceId: " + activity.TraceId.ToHexString());
Check("traceparent состоит из четырёх полей",
    traceparent.Split('-').Length == 4, "полей: " + traceparent.Split('-').Length);
activity.Stop();                                  // закрываем активность, чтобы не мешать дальше

await app.StopAsync();                            // останавливаем сервер

Console.WriteLine();                              // пустая строка перед итогом
Console.WriteLine($"Проверок: {total}, расхождений: {failures}");
return failures == 0 ? 0 : 1;                     // код возврата: 0 — всё сошлось
