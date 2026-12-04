// Стенд главы 18 «HTTP и веб-сервер: сокеты и Kestrel».
// Поднимает настоящий Kestrel на свободном порту и говорит с ним сырыми байтами по TCP —
// без HttpClient и curl, чтобы видеть, что именно сервер отдаёт в ответ на кривой запрос.
// Каждый факт печатается строкой «ok/ПРОВАЛ»; при расхождении процесс завершается кодом 1.
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// Счётчик расхождений: упадёт в exit code 1 в конце
var failures = 0;

// Печать одной проверки: что проверяли, совпало ли, что получилось
void Check(string name, bool ok, string details)
{
    Console.WriteLine((ok ? "ok    " : "ПРОВАЛ") + " | " + name + " | " + details);
    if (!ok) failures++;
}

// ---------- 1. Значения по умолчанию: что Kestrel ограничивает «из коробки» ----------
Console.WriteLine("== 1. Значения по умолчанию (new KestrelServerLimits / KestrelServerOptions / SocketTransportOptions) ==");
var lim = new KestrelServerLimits();                     // дефолтные лимиты сервера
var kso = new KestrelServerOptions();                    // дефолтные опции сервера
var sock = new SocketTransportOptions();                 // дефолтные опции сокетного транспорта

// Лимиты, которые чаще всего видят в логах и на собеседовании
Check("MaxRequestLineSize", lim.MaxRequestLineSize == 8192, lim.MaxRequestLineSize.ToString());
Check("MaxRequestHeaderCount", lim.MaxRequestHeaderCount == 100, lim.MaxRequestHeaderCount.ToString());
Check("MaxRequestHeadersTotalSize", lim.MaxRequestHeadersTotalSize == 32768, lim.MaxRequestHeadersTotalSize.ToString());
Check("MaxRequestBodySize", lim.MaxRequestBodySize == 30_000_000, lim.MaxRequestBodySize.ToString() ?? "null");
Check("MaxRequestBufferSize", lim.MaxRequestBufferSize == 1_048_576, lim.MaxRequestBufferSize.ToString() ?? "null");
Check("MaxResponseBufferSize", lim.MaxResponseBufferSize == 65_536, lim.MaxResponseBufferSize.ToString() ?? "null");
Check("KeepAliveTimeout", lim.KeepAliveTimeout == TimeSpan.FromSeconds(130), lim.KeepAliveTimeout.ToString());
Check("RequestHeadersTimeout", lim.RequestHeadersTimeout == TimeSpan.FromSeconds(30), lim.RequestHeadersTimeout.ToString());
Check("MaxConcurrentConnections", lim.MaxConcurrentConnections is null, lim.MaxConcurrentConnections?.ToString() ?? "null (без лимита)");
Check("MaxConcurrentUpgradedConnections", lim.MaxConcurrentUpgradedConnections is null, lim.MaxConcurrentUpgradedConnections?.ToString() ?? "null (без лимита)");
Check("MinRequestBodyDataRate", lim.MinRequestBodyDataRate?.BytesPerSecond == 240 && lim.MinRequestBodyDataRate?.GracePeriod == TimeSpan.FromSeconds(5),
    $"{lim.MinRequestBodyDataRate?.BytesPerSecond} байт/с, льготные {lim.MinRequestBodyDataRate?.GracePeriod}");
Check("MinResponseDataRate", lim.MinResponseDataRate?.BytesPerSecond == 240 && lim.MinResponseDataRate?.GracePeriod == TimeSpan.FromSeconds(5),
    $"{lim.MinResponseDataRate?.BytesPerSecond} байт/с, льготные {lim.MinResponseDataRate?.GracePeriod}");
Check("Http2.MaxStreamsPerConnection", lim.Http2.MaxStreamsPerConnection == 100, lim.Http2.MaxStreamsPerConnection.ToString());
Check("Http2.MaxFrameSize", lim.Http2.MaxFrameSize == 16_384, lim.Http2.MaxFrameSize.ToString());
Check("AddServerHeader", kso.AddServerHeader, kso.AddServerHeader.ToString());
Check("AllowSynchronousIO", !kso.AllowSynchronousIO, kso.AllowSynchronousIO.ToString());
Check("SocketTransportOptions.Backlog", sock.Backlog == 512, sock.Backlog.ToString());
Check("SocketTransportOptions.IOQueueCount", sock.IOQueueCount == Environment.ProcessorCount,
    $"{sock.IOQueueCount} (ProcessorCount = {Environment.ProcessorCount})");

// ---------- 2. Поднимаем настоящий Kestrel на свободном порту ----------
var captured = new ListLoggerProvider();                                  // ловим лог старта: он же попадёт в книгу
var builder = WebApplication.CreateBuilder();                             // обычное приложение ASP.NET Core
builder.Logging.ClearProviders();                                         // убираем консольный лог, чтобы не смешивался с отчётом
builder.Logging.AddProvider(captured);                                    // вместо него — свой провайдер в список
builder.Logging.SetMinimumLevel(LogLevel.Information);                    // «Now listening on» пишется на Information
builder.WebHost.ConfigureKestrel(o =>
{
    o.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(2);             // slowloris-тест не должен ждать дефолтные 30 с
    o.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(2);                  // простой на соединении — тоже 2 с вместо 130
    o.Limits.MaxRequestBodySize = 1000;                                   // маленький лимит: 413 видно на 2 КБ тела
    o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http1AndHttp2);  // порт 0 — свободный от ОС
});

var app = builder.Build();                                                // собираем приложение
app.MapGet("/", (HttpContext ctx) => $"ok {ctx.Request.Protocol} {ctx.Request.Path}\n");  // эхо: что сервер увидел
app.MapGet("/big", async (HttpContext ctx) =>
{
    ctx.Response.ContentType = "text/plain";                              // длину ответа не объявляем специально
    await ctx.Response.Body.WriteAsync(new byte[100_000]);                // 100 КБ: посмотрим на Transfer-Encoding
});
app.MapPost("/submit", async (HttpContext ctx) =>
{
    using var ms = new MemoryStream();                                    // копим тело запроса в памяти
    await ctx.Request.Body.CopyToAsync(ms);                               // читаем всё тело
    await ctx.Response.WriteAsync($"got {ms.Length}\n");                  // отвечаем, сколько пришло
});
app.MapGet("/sync", (HttpContext ctx) =>
{
    try
    {
        ctx.Response.Body.Write(new byte[] { 65 }, 0, 1);                 // синхронная запись при AllowSynchronousIO = false
        return Results.Text("не бросило");                                // сюда попадём, если запись разрешена
    }
    catch (Exception ex)
    {
        return Results.Text(ex.GetType().Name + ": " + ex.Message);       // текст исключения отдаём как ответ
    }
});

await app.StartAsync();                                                   // старт: с этого момента порт слушает
var address = app.Services.GetRequiredService<IServer>()                  // сам сервер
    .Features.Get<IServerAddressesFeature>()!                             // его адреса
    .Addresses.First();                                                   // единственный — loopback
var port = new Uri(address).Port;                                         // порт, выбранный ОС
Console.WriteLine($"\n== 2. Kestrel слушает {address} (порт {port}) ==");
Check("строка старта в логе", captured.Messages.Any(m => m.Contains("Now listening on:")),
    captured.Messages.FirstOrDefault(m => m.Contains("Now listening on:")) ?? "нет строки");
Check("строка «Application started»", captured.Messages.Any(m => m.Contains("Application started")),
    captured.Messages.FirstOrDefault(m => m.Contains("Application started")) ?? "нет строки");
Check("тип сервера — KestrelServer", app.Services.GetRequiredService<IServer>().GetType().Name.Contains("Kestrel"),
    app.Services.GetRequiredService<IServer>().GetType().Name);

// Второе приложение — только чтобы проверить HTTP/2 без TLS (h2c) на отдельном порту
var h2Builder = WebApplication.CreateBuilder();                           // своё приложение для h2c
h2Builder.Logging.ClearProviders();                                       // логи не нужны
h2Builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2));
var h2App = h2Builder.Build();                                            // собираем
h2App.MapGet("/", (HttpContext ctx) => $"ok {ctx.Request.Protocol}\n");   // эхо протокола
await h2App.StartAsync();                                                 // старт h2c-сервера
var h2Port = new Uri(h2App.Services.GetRequiredService<IServer>()         // его адрес
    .Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;    // и порт
Console.WriteLine($"h2c-сервер: порт {h2Port} (HttpProtocols.Http2 без TLS)");

// ---------- 3. HTTP/1.1 по сырому TCP: что видно в байтах ----------
Console.WriteLine("\n== 3. HTTP/1.1: обмен в байтах ==");
var plain = await SendAsync(port, "GET / HTTP/1.1\r\nHost: probe\r\n\r\n", 300);
var head = plain.Split("\r\n\r\n")[0];                                    // только заголовки ответа
Console.WriteLine("--- ответ на GET / (заголовки) ---\n" + head);
Check("статус 200", head.StartsWith("HTTP/1.1 200"), FirstLine(plain));
Check("заголовок Server: Kestrel", head.Contains("Server: Kestrel"), "Kestrel представляется сам");
Check("заголовок Date", head.Contains("\r\nDate: "), "дата ставится сервером");
Check("Connection: close не пришёл", !head.Contains("Connection: close"), "в HTTP/1.1 соединение по умолчанию остаётся");

var two = await SendAsync(port,                                          // два запроса в одном TCP-соединении
    "GET / HTTP/1.1\r\nHost: probe\r\n\r\n" + "GET / HTTP/1.1\r\nHost: probe\r\n\r\n", 500);
var responses = CountOf(two, "HTTP/1.1 200");                            // сколько статусных строк пришло
Check("два запроса — одно соединение", responses == 2, $"статусных строк: {responses}");

var http10 = await SendAsync(port, "GET / HTTP/1.0\r\n\r\n", 300);      // в HTTP/1.0 Host не обязателен
Check("HTTP/1.0 → Connection: close", http10.Contains("Connection: close"), FirstLine(http10));

var noHost = await SendAsync(port, "GET / HTTP/1.1\r\n\r\n", 300);      // Host в HTTP/1.1 обязателен
Check("HTTP/1.1 без Host → 400", noHost.StartsWith("HTTP/1.1 400"), FirstLine(noHost));

var chunked = await SendAsync(port, "GET /big HTTP/1.1\r\nHost: probe\r\n\r\n", 800);
Check("нет Content-Length → Transfer-Encoding: chunked",
    chunked.Split("\r\n\r\n")[0].Contains("Transfer-Encoding: chunked"), "тело пойдёт кусками");

var sync = await SendAsync(port, "GET /sync HTTP/1.1\r\nHost: probe\r\n\r\n", 300);
Check("AllowSynchronousIO=false → синхронная запись бросает", sync.Contains("Synchronous operations are disallowed"),
    sync.Split("\r\n\r\n").Last().Trim());

// ---------- 4. Что Kestrel отвергает сам, до вызова метода ----------
Console.WriteLine("\n== 4. Отказы на уровне сервера ==");
var longUri = await SendAsync(port, "GET /" + new string('a', 20_000) + " HTTP/1.1\r\nHost: probe\r\n\r\n", 300);
Check("строка запроса > 8192 → 414", longUri.StartsWith("HTTP/1.1 414"), FirstLine(longUri));

var bigHeaders = await SendAsync(port, "GET / HTTP/1.1\r\nHost: probe\r\nX-Big: " + new string('b', 40_000) + "\r\n\r\n", 400);
Check("заголовки > 32768 → 431", bigHeaders.StartsWith("HTTP/1.1 431"), FirstLine(bigHeaders));

var payload = new string('c', 2000);                                      // 2 КБ при лимите 1000 байт
var tooBig = await SendAsync(port, $"POST /submit HTTP/1.1\r\nHost: probe\r\nContent-Length: {payload.Length}\r\n\r\n{payload}", 400);
Check("тело > MaxRequestBodySize → 413", tooBig.StartsWith("HTTP/1.1 413"), FirstLine(tooBig));

using (var slow = new TcpClient())                                        // slowloris: заголовки не дописаны
{
    await slow.ConnectAsync(IPAddress.Loopback, port);                    // подключились
    using var slowStream = slow.GetStream();                              // поток этого соединения
    await slowStream.WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: pro"));  // оборвались на полуслове
    await Task.Delay(3000);                                               // ждём дольше RequestHeadersTimeout (2 с)
    var got = await ReadAsync(slowStream, 300);                           // читаем, что ответил сервер
    var slowText = Encoding.Latin1.GetString(got);                        // ответ как текст
    Check("недописанные заголовки → 408 и закрытие", slowText.StartsWith("HTTP/1.1 408"),
        FirstLine(slowText) + $" (принято байт: {got.Length})");
}

var manyHeaders = string.Concat(Enumerable.Range(0, 150).Select(i => $"X-H{i}: v\r\n"));  // 150 заголовков при лимите 100
var headerCount = await SendAsync(port, "GET / HTTP/1.1\r\nHost: probe\r\n" + manyHeaders + "\r\n", 300);
Check("заголовков больше 100 → 431", headerCount.StartsWith("HTTP/1.1 431"), FirstLine(headerCount));

using (var idle = new TcpClient())                                        // keep-alive: простой дольше KeepAliveTimeout (2 с)
{
    await idle.ConnectAsync(IPAddress.Loopback, port);                    // подключились
    using var idleStream = idle.GetStream();                              // поток соединения
    await idleStream.WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: probe\r\n\r\n"));  // один запрос
    await ReadAsync(idleStream, 500);                                     // прочитали ответ
    await Task.Delay(3000);                                               // ждём дольше KeepAliveTimeout
    var afterIdle = await ReadAsync(idleStream, 300);                     // сервер должен закрыть соединение
    Check("простой дольше KeepAliveTimeout → соединение закрыто", afterIdle.Length == 0, $"принято байт: {afterIdle.Length}");
}

// ---------------- вспомогательные функции ----------------
static async Task<byte[]> ExchangeAsync(int port, byte[] request, int waitMs)
{
    using var client = new TcpClient();                                    // новое TCP-соединение
    await client.ConnectAsync(IPAddress.Loopback, port);                   // соединяемся с Kestrel
    using var stream = client.GetStream();                                 // поток байтов
    await stream.WriteAsync(request);                                      // отправляем запрос как есть
    await stream.FlushAsync();                                             // досылаем буфер
    return await ReadAsync(stream, waitMs);                                // читаем ответ до закрытия или таймаута
}

static async Task<byte[]> ReadAsync(NetworkStream stream, int waitMs)
{
    using var ms = new MemoryStream();                                     // сюда складываем принятые байты
    var buffer = new byte[8192];                                           // порция чтения
    using var cts = new CancellationTokenSource(waitMs);                   // «сколько ждём ответа»
    try
    {
        while (true)
        {
            var n = await stream.ReadAsync(buffer, cts.Token);             // очередная порция
            if (n == 0) break;                                             // 0 — сервер закрыл соединение
            ms.Write(buffer, 0, n);                                        // дописываем принятое
        }
    }
    catch (OperationCanceledException) { }                                 // таймаут — нормальный конец чтения
    catch (IOException) { }                                                // сброс соединения — тоже конец
    return ms.ToArray();                                                   // всё, что успели принять
}

static async Task<string> SendAsync(int port, string request, int waitMs)
    => Encoding.Latin1.GetString(await ExchangeAsync(port, Encoding.UTF8.GetBytes(request), waitMs));

static string FirstLine(string response)
    => response.Split("\r\n")[0] is { Length: > 0 } line ? line : "(пустой ответ)";

static int CountOf(string text, string pattern)
{
    var count = 0;                                                         // сколько раз встретили
    var index = text.IndexOf(pattern, StringComparison.Ordinal);            // первое вхождение
    while (index >= 0)
    {
        count++;                                                           // нашли ещё одно
        index = text.IndexOf(pattern, index + pattern.Length, StringComparison.Ordinal);
    }
    return count;
}

// ---------- 5. HTTP/2 по cleartext (prior knowledge) ----------
Console.WriteLine("\n== 5. HTTP/2 без TLS ==");
var preface = Encoding.ASCII.GetBytes("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"); // предисловие клиента HTTP/2
var onHttp1 = await ExchangeAsync(port, preface, 400);                    // порт с Http1AndHttp2 (без TLS)
var onH2Port = await ExchangeAsync(h2Port, preface, 400);                 // порт с HttpProtocols.Http2
var hexHttp1 = string.Join(' ', onHttp1.Take(12).Select(b => b.ToString("x2")));   // первые байты ответа
var hexH2 = string.Join(' ', onH2Port.Take(12).Select(b => b.ToString("x2")));     // то же на h2c-порту
Check("Http1AndHttp2 без TLS → HTTP/2 не включается (кадр GOAWAY, тип 7)",
    onHttp1.Length > 3 && onHttp1[3] == 0x07, $"первые байты: {hexHttp1}");
Check("HttpProtocols.Http2 без TLS → кадр SETTINGS (тип 4)",
    onH2Port.Length > 3 && onH2Port[3] == 0x04, $"первые байты: {hexH2}");

// ---------- 6. HTTP/3 без TLS: Kestrel отказывается стартовать ----------
Console.WriteLine("\n== 6. HTTP/3 ==");
var h3Builder = WebApplication.CreateBuilder();                            // второе приложение — только ради проверки
h3Builder.Logging.ClearProviders();                                        // лишние логи не нужны
h3Builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http3));
var h3 = h3Builder.Build();                                                // собираем
var h3Message = "старт прошёл — HTTP/3 без TLS разрешён";                  // текст по умолчанию, если исключения не будет
try
{
    await h3.StartAsync();                                                 // по идее здесь должно упасть
    await h3.StopAsync();                                                  // если не упало — аккуратно останавливаем
}
catch (Exception ex)
{
    h3Message = ex.GetType().Name + ": " + ex.Message;                      // что именно сказал Kestrel
}
Console.WriteLine("HTTP/3 без TLS → " + h3Message);
Check("HTTP/3 без TLS не стартует", !h3Message.StartsWith("старт прошёл"), h3Message);

await app.StopAsync();                                                     // гасим основной сервер
await h2App.StopAsync();                                                   // и h2c-сервер
Console.WriteLine($"\nРасхождений: {failures}");                           // итог стенда
return failures == 0 ? 0 : 1;                                              // exit code: 0 — всё сошлось

// Провайдер логов, который складывает сообщения в список: так стенд видит лог старта
sealed class ListLoggerProvider : ILoggerProvider
{
    public List<string> Messages { get; } = new();                         // всё, что залогировали
    public ILogger CreateLogger(string categoryName) => new ListLogger(Messages);  // логгер на категорию
    public void Dispose() { }                                              // закрывать нечего
}

// Минимальный логгер: складывает готовый текст сообщения
sealed class ListLogger : ILogger
{
    private readonly List<string> _sink;                                   // общий список сообщений
    public ListLogger(List<string> sink) => _sink = sink;                  // запоминаем, куда писать
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;  // областей не держим
    public bool IsEnabled(LogLevel logLevel) => true;                      // пишем всё, что дадут
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => _sink.Add(formatter(state, exception));  // текст в список
}




