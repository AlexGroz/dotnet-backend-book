// Стенд главы 12 «Безопасность: токены доступа и контекст пользователя».
//
// Вопросы, на которые отвечает прогон (а не память):
//   1. Что отвечает шлюз без токена и с токеном, подписанным чужим ключом.
//   2. Что происходит, если просто пробросить пользовательский токен в сервис (token passthrough).
//   3. Что даёт token exchange: отдельный токен под аудиторию и скоуп каждого сервиса.
//   4. Чем 401 отличается от 403 (нет удостоверения против нехватки прав).
//   5. Чем опасно доверие заголовку X-User-Id внутри сервиса, если шлюз «уже проверил».

using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

var failures = 0;                                                                  // счётчик расхождений
var checks = 0;                                                                    // счётчик проверок

void Check(string name, bool ok, string details)                                   // печать одной проверки
{
    Console.WriteLine((ok ? "ok    " : "ПРОВАЛ") + " | " + name + " | " + details); // строка результата
    checks++;                                                                      // ещё одна проверка
    if (!ok) failures++;                                                           // расхождение запоминаем
}

var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("demo-signing-key-that-is-long-enough-32b!"));   // ключ подписи STS
var sts = new TokenIssuer(key);                                                    // «STS»: выпускает токены
var billingUrl = "";                                                               // адрес billing — узнаем после старта
var ordersUrl = "";                                                                // адрес orders
var gatewayUrl = "";                                                               // адрес шлюза

WebApplication Build(string audience, Action<WebApplication> routes, Action<AuthorizationOptions>? policies = null)
{
    var builder = WebApplication.CreateBuilder();                                  // отдельный хост в своём процессе-сервисе
    builder.WebHost.UseUrls("http://127.0.0.1:0");                                 // порт выберет ОС
    builder.Logging.ClearProviders();                                              // логи хостов не нужны
    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)     // проверка bearer-токена
        .AddJwtBearer(options =>                                                   // параметры валидации JWT
        {
            options.MapInboundClaims = false;                                     // иначе «sub» переименуется в nameidentifier
            options.TokenValidationParameters = new TokenValidationParameters      // что именно проверяем
            {
                ValidIssuer = "demo-sts",                                      // наш STS
                ValidAudience = audience,                                      // своя аудитория сервиса
                IssuerSigningKey = key,                                        // ключ проверки подписи
                ValidateIssuer = true,                                         // issuer обязателен
                ValidateAudience = true,                                       // audience обязательна
                ValidateLifetime = true,                                       // срок действия проверяется
                ValidateIssuerSigningKey = true,                               // подпись проверяется
            };
        });
    builder.Services.AddAuthorization(o => policies?.Invoke(o));                   // именованные политики прав
    builder.Services.AddHttpClient();                                              // HttpClient из DI
    var app = builder.Build();                                                     // собрали приложение
    app.UseAuthentication();                                                       // сначала «кто это»
    app.UseAuthorization();                                                        // потом «что ему можно»
    routes(app);                                                                   // маршруты сервиса
    return app;                                                                    // собранный, но не запущенный хост
}

// --- billing: лист цепочки; пускает только токены своей аудитории и со своим скоупом ---
var billing = Build("billing-api", app =>
{
    app.MapPost("/charge", (ClaimsPrincipal user) =>                              // платёж по заказу
            Results.Ok(new { charged = true, sub = user.FindFirst("sub")?.Value }))   // отвечаем sub из проверенного токена
        .RequireAuthorization("scope:billing.write");                             // нужен скоуп billing.write
}, o => o.AddPolicy("scope:billing.write", p => p.RequireClaim("scope", "billing.write")));

// --- orders: своя аудитория и скоуп; в billing идёт с обменянным токеном ---
var orders = Build("orders-api", app =>
{
    app.MapGet("/unsafe/whoami", (HttpContext ctx) =>                             // НЕбезопасный пример: верим заголовку
        Results.Ok(new { user = ctx.Request.Headers["X-User-Id"].ToString() }));  // токен тут вообще не проверяется
    app.MapPost("/order", async (ClaimsPrincipal user, IHttpClientFactory factory) =>   // оформление заказа
        {
            var sub = user.FindFirst("sub")?.Value ?? "?";                        // кто пользователь — из проверенного токена
            var billingToken = sts.Issue("billing-api", sub, "billing.write");    // token exchange: новый токен под billing
            using var client = factory.CreateClient();                            // клиент к billing
            using var request = new HttpRequestMessage(HttpMethod.Post, billingUrl + "/charge");   // запрос в billing
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", billingToken);   // свой токен, не пользовательский
            using var response = await client.SendAsync(request);                 // выполняем вызов
            return Results.Ok(new { sub, billing = (int)response.StatusCode });   // sub и код ответа billing
        })
        .RequireAuthorization("scope:orders.write");                              // нужен скоуп orders.write
}, o => o.AddPolicy("scope:orders.write", p => p.RequireClaim("scope", "orders.write")));

// --- шлюз: пускает пользователя и обменивает его токен на токен для orders ---
var gateway = Build("gateway", app =>
{
    app.MapGet("/checkout", async (ClaimsPrincipal user, IHttpClientFactory factory) =>   // точка входа снаружи
        {
            var sub = user.FindFirst("sub")?.Value ?? "?";                        // кто пришёл — из пользовательского токена
            var ordersToken = sts.Issue("orders-api", sub, "orders.write");       // token exchange: токен под orders
            using var client = factory.CreateClient();                            // клиент к orders
            using var request = new HttpRequestMessage(HttpMethod.Post, ordersUrl + "/order");   // запрос в orders
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ordersToken);   // подставляем обменянный токен
            using var response = await client.SendAsync(request);                 // выполняем вызов
            var body = await response.Content.ReadAsStringAsync();                // ответ orders
            return Results.Text(body, "application/json", statusCode: (int)response.StatusCode);   // отдаём наружу как есть
        })
        .RequireAuthorization("scope:checkout");                                  // пользовательский токен со скоупом checkout
}, o => o.AddPolicy("scope:checkout", p => p.RequireClaim("scope", "checkout")));

await billing.StartAsync();                                                        // поднимаем лист
billingUrl = billing.Urls.First();                                                 // его адрес
await orders.StartAsync();                                                         // средний сервис
ordersUrl = orders.Urls.First();                                                   // его адрес
await gateway.StartAsync();                                                        // и шлюз
gatewayUrl = gateway.Urls.First();                                                 // адрес шлюза


// --- вызовы: как ведёт себя цепочка ---
using var http = new HttpClient();                                                 // «пользователь» снаружи

async Task<(int Status, string Body)> CallAsync(string url, string? token, string method = "GET",
    string? headerName = null, string? headerValue = null)                        // один вызов с bearer и (опционально) заголовком
{
    using var request = new HttpRequestMessage(new HttpMethod(method), url);      // запрос
    if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);   // bearer
    if (headerName is not null) request.Headers.TryAddWithoutValidation(headerName, headerValue);           // доп. заголовок
    using var response = await http.SendAsync(request);                           // выполняем
    return ((int)response.StatusCode, await response.Content.ReadAsStringAsync()); // статус и тело
}

var noToken = await CallAsync(gatewayUrl + "/checkout", null);                    // шлюз без токена
Check("шлюз без токена отвечает 401", noToken.Status == 401, noToken.Status.ToString());

var foreignKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("another-signing-key-of-32-plus-bytes!!"));   // чужой ключ
var forgedToken = new TokenIssuer(foreignKey).Issue("gateway", "user-42", "checkout");   // токен, подписанный чужим
var forged = await CallAsync(gatewayUrl + "/checkout", forgedToken);              // шлюз с чужим ключом подписи
Check("шлюз с чужим ключом подписи отвечает 401", forged.Status == 401, forged.Status.ToString());

var userToken = sts.Issue("gateway", "user-42", "checkout");                     // нормальный пользовательский токен
var defaultHandler = new JwtSecurityTokenHandler();                               // поведение по умолчанию: MapInboundClaims = true
var defaultPrincipal = defaultHandler.ValidateToken(userToken, new TokenValidationParameters   // валидируем токен «как обычно»
{
    ValidIssuer = "demo-sts", ValidAudience = "gateway", IssuerSigningKey = key,  // те же параметры, что у шлюза
    ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true, ValidateIssuerSigningKey = true,
}, out _);
var mappedTypes = string.Join(",", defaultPrincipal.Claims.Select(c => c.Type));  // какие типы claim получились
Check("по умолчанию JwtBearer переименовывает sub в nameidentifier",
    !defaultPrincipal.HasClaim("sub", "user-42") && mappedTypes.Contains("nameidentifier"), mappedTypes);

var chain = await CallAsync(gatewayUrl + "/checkout", userToken);                 // вся цепочка одним вызовом
Check("пользовательский токен проходит цепочку шлюз → orders → billing",
    chain.Status == 200 && chain.Body.Contains("user-42") && chain.Body.Contains("\"billing\":200"), $"{chain.Status}: {chain.Body}");

var passthrough = await CallAsync(ordersUrl + "/order", userToken, "POST");       // просто пробросили пользовательский токен
Check("пасс-тру: пользовательский токен (aud=gateway) в orders даёт 401", passthrough.Status == 401, passthrough.Status.ToString());

var ordersToken = sts.Issue("orders-api", "user-42", "orders.write");             // токен, обменянный под orders
var exchanged = await CallAsync(ordersUrl + "/order", ordersToken, "POST");       // orders с обменянным токеном
Check("token exchange: токен под orders (aud=orders-api) принимается",
    exchanged.Status == 200 && exchanged.Body.Contains("\"billing\":200"), $"{exchanged.Status}: {exchanged.Body}");

var billingWithUser = await CallAsync(billingUrl + "/charge", userToken, "POST"); // billing с пользовательским токеном
Check("billing не принимает пользовательский токен: 401", billingWithUser.Status == 401, billingWithUser.Status.ToString());

var billingToken = sts.Issue("billing-api", "user-42", "billing.write");         // токен, обменянный под billing
var billingOk = await CallAsync(billingUrl + "/charge", billingToken, "POST");    // billing с его токеном
Check("billing принимает свой токен и видит того же пользователя",
    billingOk.Status == 200 && billingOk.Body.Contains("user-42"), $"{billingOk.Status}: {billingOk.Body}");

var noScope = await CallAsync(ordersUrl + "/order", sts.Issue("orders-api", "user-42"), "POST");   // токен без скоупа
Check("токен без скоупа: не 401, а 403 (аутентификация есть, прав нет)", noScope.Status == 403, noScope.Status.ToString());

var wrongScope = await CallAsync(billingUrl + "/charge", sts.Issue("billing-api", "user-42", "orders.write"), "POST");   // чужой скоуп
Check("чужой скоуп на billing тоже 403", wrongScope.Status == 403, wrongScope.Status.ToString());

var spoof = await CallAsync(ordersUrl + "/unsafe/whoami", null, "GET", "X-User-Id", "999");   // подделанный заголовок
Check("подделанный X-User-Id принимается незащищённым эндпоинтом", spoof.Status == 200 && spoof.Body.Contains("999"), $"{spoof.Status}: {spoof.Body}");

var foreignOrders = new TokenIssuer(foreignKey).Issue("orders-api", "user-42", "orders.write");   // чужой ключ, верная аудитория
var badSignature = await CallAsync(ordersUrl + "/order", foreignOrders, "POST");   // подпись не та
Check("сервис сам проверяет подпись: чужой ключ → 401", badSignature.Status == 401, badSignature.Status.ToString());


await gateway.StopAsync();                                                         // останавливаем хосты
await orders.StopAsync();                                                          // по одному
await billing.StopAsync();                                                         // и лист

Console.WriteLine($"Проверок: {checks}, расхождений: {failures}");                  // итог прогона
return failures == 0 ? 0 : 1;                                                      // код возврата

sealed class TokenIssuer(SymmetricSecurityKey key)                                 // «STS»: выпускает подписанные JWT
{
    public string Issue(string audience, string subject, string? scopes = null)   // токен для конкретной аудитории
    {
        var claims = new List<Claim> { new("sub", subject) };                     // кто пользователь
        if (scopes is not null) claims.Add(new Claim("scope", scopes));           // какие права (может отсутствовать)
        var token = new JwtSecurityToken(                                         // собираем JWT
            issuer: "demo-sts",                                                   // наш issuer
            audience: audience,                                                   // аудитория сервиса
            claims: claims,                                                       // содержимое
            expires: DateTime.UtcNow.AddMinutes(5),                               // короткий срок жизни
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));   // подпись HMAC
        return new JwtSecurityTokenHandler().WriteToken(token);                   // строковый токен
    }
}

