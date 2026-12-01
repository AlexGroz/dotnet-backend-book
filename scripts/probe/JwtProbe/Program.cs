// Стенд для утверждений книги о заголовке JWT (ch35-authentication.html).
// Поднимает минимальный API в этом же процессе (порт выбирает ОС), прогоняет набор токенов
// через четыре конфигурации JwtBearer и сверяет ответы с ожидаемыми.
// Запуск: dotnet run --project scripts/probe/JwtProbe      (код возврата 1 — если что-то разошлось)

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.IdentityModel.Tokens;

// два ключа со своими kid — как набор в jwks_uri у реального провайдера
const string Secret1 = "key-one-0123456789-0123456789-012";
const string Secret2 = "key-two-0123456789-0123456789-012";
var key1 = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Secret1)) { KeyId = "k1" };
var key2 = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Secret2)) { KeyId = "k2" };

var builder = WebApplication.CreateBuilder();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
// порт 0 — свободный порт выбирает ОС, поэтому стенд не конфликтует с локальными сервисами
builder.WebHost.UseUrls("http://127.0.0.1:0");

// общие для всех схем параметры: наш издатель и наша аудитория
static TokenValidationParameters Common() => new()
{
    ValidIssuer = "https://issuer.example",
    ValidAudience = "orders-api",
};

builder.Services.AddAuthentication()
    // A: один ключ — kid из токена не нужен
    .AddJwtBearer("A", o =>
    {
        var p = Common();
        p.IssuerSigningKeys = new[] { key1 };
        o.TokenValidationParameters = p;
    })
    // B: два ключа — обработчик выбирает ключ по kid
    .AddJwtBearer("B", o =>
    {
        var p = Common();
        p.IssuerSigningKeys = new[] { key1, key2 };
        o.TokenValidationParameters = p;
    })
    // C: один ключ + проверка typ по RFC 9068
    .AddJwtBearer("C", o =>
    {
        var p = Common();
        p.IssuerSigningKey = key1;
        p.ValidTypes = new[] { "at+jwt" };
        o.TokenValidationParameters = p;
    })
    // D: один ключ, но подпись не обязательна — так проходит alg=none
    .AddJwtBearer("D", o =>
    {
        var p = Common();
        p.IssuerSigningKey = key1;
        p.RequireSignedTokens = false;
        o.TokenValidationParameters = p;
    });
builder.Services.AddAuthorization();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
foreach (var scheme in new[] { "A", "B", "C", "D" })
{
    var name = scheme;
    app.MapGet($"/{name.ToLowerInvariant()}/who", (HttpContext ctx) => Results.Text(ctx.User.Identity?.Name ?? "?"))
       .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = name });
}

await app.StartAsync();
var address = app.Services.GetRequiredService<IServer>()
    .Features.Get<IServerAddressesFeature>()!.Addresses.First();
using var http = new HttpClient { BaseAddress = new Uri(address) };

// токен собираем руками: header.payload.signature, base64url без выравнивания
static string Token(object header, string secret)
{
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var payload = new Dictionary<string, object>
    {
        ["sub"] = "alice",
        ["iss"] = "https://issuer.example",
        ["aud"] = "orders-api",
        ["nbf"] = now - 60,
        ["exp"] = now + 3600,
    };
    static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    var head = B64(JsonSerializer.SerializeToUtf8Bytes(header));
    var body = B64(JsonSerializer.SerializeToUtf8Bytes(payload));
    if (secret.Length == 0) return head + "." + body + ".";        // alg=none: подписи нет
    var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes(head + "." + body));
    return head + "." + body + "." + B64(mac);
}

// ожидаемые коды ответов по схемам A, B, C, D — те же значения, что в таблицах главы
var cases = new (string Name, string Token, int[] Expected)[]
{
    ("typ=JWT, без kid, подпись k1",      Token(new { alg = "HS256", typ = "JWT" }, Secret1),              new[] { 200, 200, 401, 200 }),
    ("typ=at+jwt, без kid, подпись k1",   Token(new { alg = "HS256", typ = "at+jwt" }, Secret1),          new[] { 200, 200, 200, 200 }),
    ("typ нет, без kid, подпись k1",      Token(new { alg = "HS256" }, Secret1),                          new[] { 200, 200, 401, 200 }),
    ("kid=k2, подпись k1",                Token(new { alg = "HS256", typ = "JWT", kid = "k2" }, Secret1), new[] { 200, 401, 401, 200 }),
    ("kid=k1, подпись k1",                Token(new { alg = "HS256", typ = "JWT", kid = "k1" }, Secret1), new[] { 200, 200, 401, 200 }),
    ("kid=k1, подпись k2",                Token(new { alg = "HS256", typ = "JWT", kid = "k1" }, Secret2), new[] { 401, 401, 401, 401 }),
    ("kid=k2, подпись k2",                Token(new { alg = "HS256", typ = "JWT", kid = "k2" }, Secret2), new[] { 401, 200, 401, 401 }),
    ("kid=k9 (нет в наборе), подпись k1", Token(new { alg = "HS256", typ = "JWT", kid = "k9" }, Secret1), new[] { 200, 200, 401, 200 }),
    ("alg=none, подписи нет",             Token(new { alg = "none", typ = "JWT" }, ""),                   new[] { 401, 401, 401, 200 }),
};

string[] schemes = { "A", "B", "C", "D" };

Console.WriteLine("A: IssuerSigningKeys=[k1]   B: [k1,k2]   C: k1 + ValidTypes=[at+jwt]   D: k1 + RequireSignedTokens=false");
Console.WriteLine();
Console.WriteLine($"{"токен",-36}{"A",5}{"B",5}{"C",5}{"D",5}   итог");
var total = 0;
var ok = 0;
foreach (var (name, token, expected) in cases)
{
    var codes = new int[schemes.Length];
    for (var i = 0; i < schemes.Length; i++)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/{schemes[i].ToLowerInvariant()}/who");
        req.Headers.Authorization = new("Bearer", token);
        using var res = await http.SendAsync(req);
        codes[i] = (int)res.StatusCode;
    }
    var match = codes.SequenceEqual(expected);
    total += codes.Length;
    ok += codes.Zip(expected).Count(pair => pair.First == pair.Second);
    Console.WriteLine($"{name,-36}{codes[0],5}{codes[1],5}{codes[2],5}{codes[3],5}   {(match ? "ok" : "РАСХОЖДЕНИЕ, ждали " + string.Join("/", expected))}");
}

// отдельно — заголовок отказа для «неподписанного» токена (он цитируется в главе)
using (var req = new HttpRequestMessage(HttpMethod.Get, "/a/who"))
{
    req.Headers.Authorization = new("Bearer", cases[^1].Token);
    using var res = await http.SendAsync(req);
    Console.WriteLine();
    Console.WriteLine($"alg=none, схема A: {(int)res.StatusCode}  WWW-Authenticate: {res.Headers.WwwAuthenticate}");
}

await app.StopAsync();
Console.WriteLine();
Console.WriteLine($"итог: {ok}/{total} кодов совпало с ожидаемыми");
return ok == total ? 0 : 1;
