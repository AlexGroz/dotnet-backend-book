// Стенд для утверждений книги о политиках и требованиях (ch36-authorization.html).
// 1) метаданные типов рефлексией; 2) поведение IAuthorizationService без HTTP;
// 3) что реально приходит в context.Resource у middleware и почему ресурсный обработчик даёт 403.
// Запуск: dotnet run --project scripts/probe/AuthzProbe      (код возврата 1 — если что-то разошлось)

using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

var failures = 0;
void Check(string name, object actual, object expected)
{
    var same = Equals(actual, expected) || actual.ToString() == expected.ToString();
    if (!same) failures++;
    Console.WriteLine($"{(same ? "ok  " : "FAIL")} {name}: {actual}{(same ? "" : $"   (ждали {expected})")}");
}

// ── 1. метаданные: что вообще представляет собой требование ──────────────
Console.WriteLine("== метаданные типов ==");
Check("членов у IAuthorizationRequirement", typeof(IAuthorizationRequirement).GetMembers().Length, 0);

var denyAnonymous = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build().Requirements.Single();
var denyType = denyAnonymous.GetType();
Check("RequireAuthenticatedUser() даёт требование", denyType.Name, "DenyAnonymousAuthorizationRequirement");
Check("полей у него", denyType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Length, 0);
Check("свойств у него", denyType.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Length, 0);

var operation = typeof(OperationAuthorizationRequirement);
Check("свойств у OperationAuthorizationRequirement", operation.GetProperties().Length, 1);
Check("это свойство", operation.GetProperties().Single().Name, "Name");

// ── 2. поведение: in-process вызовы IAuthorizationService ───────────────
Console.WriteLine();
Console.WriteLine("== поведение (без HTTP) ==");

var services = new ServiceCollection();
services.AddLogging();
services.AddSingleton<IAuthorizationHandler, OwnerHandler>();
services.AddSingleton<IAuthorizationHandler, MinimumAmountHandler>();
services.AddAuthorization(o =>
{
    o.AddPolicy("marker-only", p => p.AddRequirements(new OwnerRequirement()));
    o.AddPolicy("marker+claim", p => p.AddRequirements(new OwnerRequirement()).RequireClaim("role", "admin"));
    o.AddPolicy("two-markers", p => p.AddRequirements(new OwnerRequirement(), new OwnerRequirement()));
    o.AddPolicy("authenticated", p => p.RequireAuthenticatedUser());
    o.AddPolicy("big", p => p.AddRequirements(new MinimumAmountRequirement(1000m)));
    o.AddPolicy("small", p => p.AddRequirements(new MinimumAmountRequirement(100m)));
});
#pragma warning disable ASP0000 // стенду нужен отдельный контейнер: он не часть приложения
var provider = services.BuildServiceProvider();
#pragma warning restore ASP0000
var authz = provider.GetRequiredService<IAuthorizationService>();

static ClaimsPrincipal User(string sub, string? role = null)
{
    var claims = new List<Claim> { new("sub", sub) };
    if (role != null) claims.Add(new Claim("role", role));
    return new ClaimsPrincipal(new ClaimsIdentity(claims, "test", "sub", "role"));
}

async Task<(bool Succeeded, int Calls)> Run(ClaimsPrincipal user, object? resource, string policy)
{
    OwnerHandler.Calls = 0;
    var result = await authz.AuthorizeAsync(user, resource, policy);
    return (result.Succeeded, OwnerHandler.Calls);
}

var own = new Order { OwnerSub = "alice", Amount = 900m };
var foreign = new Order { OwnerSub = "alice", Amount = 900m };

var r1 = await Run(User("alice"), own, "marker-only");
Check("свой заказ: Succeeded", r1.Succeeded, true);
Check("свой заказ: вызовов обработчика", r1.Calls, 1);

var r2 = await Run(User("bob"), foreign, "marker-only");
Check("чужой заказ: Succeeded", r2.Succeeded, false);
Check("чужой заказ: вызовов обработчика", r2.Calls, 1);

var r3 = await Run(User("alice"), own, "marker+claim");
Check("маркер + RequireClaim без роли: Succeeded", r3.Succeeded, false);

var r4 = await Run(User("alice", "admin"), own, "marker+claim");
Check("маркер + RequireClaim с ролью: Succeeded", r4.Succeeded, true);

var r5 = await Run(User("alice"), own, "two-markers");
Check("два экземпляра требования: Succeeded", r5.Succeeded, true);
Check("два экземпляра требования: вызовов обработчика", r5.Calls, 2);

var r6 = await Run(User("alice"), "order-42", "marker-only");
Check("ресурс другого типа: Succeeded", r6.Succeeded, false);
Check("ресурс другого типа: вызовов обработчика", r6.Calls, 0);

var r7 = await Run(User("alice"), own, "big");
Check("порог 1000 при сумме 900: Succeeded", r7.Succeeded, false);
var r8 = await Run(User("alice"), own, "small");
Check("порог 100 при сумме 900: Succeeded", r8.Succeeded, true);

// Succeed «чужим» экземпляром требования: сравнение по ссылке
var foreignInstance = new AuthorizationHandlerContext(new[] { new OwnerRequirement() }, User("alice"), null);
foreignInstance.Succeed(new OwnerRequirement());
Check("Succeed(другой экземпляр): HasSucceeded", foreignInstance.HasSucceeded, false);
Check("Succeed(другой экземпляр): в ожидании", foreignInstance.PendingRequirements.Count(), 1);

var ownInstance = new AuthorizationHandlerContext(new[] { new OwnerRequirement() }, User("alice"), null);
ownInstance.Succeed(ownInstance.Requirements.First());
Check("Succeed(экземпляр из политики): HasSucceeded", ownInstance.HasSucceeded, true);
Check("Succeed(экземпляр из политики): в ожидании", ownInstance.PendingRequirements.Count(), 0);

await provider.DisposeAsync();

// ── 3. web: что приходит в context.Resource и что даёт ресурсный обработчик ──
Console.WriteLine();
Console.WriteLine("== web: RequireAuthorization ==");

var builder = WebApplication.CreateBuilder();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
// порт 0 — свободный порт выбирает ОС
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Services.AddAuthentication("Fake").AddScheme<AuthenticationSchemeOptions, FakeAuth>("Fake", null);
builder.Services.AddSingleton<IAuthorizationHandler, AnyResourceHandler>();
builder.Services.AddSingleton<IAuthorizationHandler, OrderResourceHandler>();
builder.Services.AddAuthorization(o =>
{
    o.AddPolicy("any-resource", p => p.AddRequirements(new AnyResourceRequirement()));
    o.AddPolicy("order-resource", p => p.AddRequirements(new OrderResourceRequirement()));
});

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/any", () => $"обработчик видит resource = {AnyResourceHandler.Resource}")
   .RequireAuthorization("any-resource");
app.MapGet("/order", () => "ok").RequireAuthorization("order-resource");

await app.StartAsync();
var address = app.Services.GetRequiredService<IServer>()
    .Features.Get<IServerAddressesFeature>()!.Addresses.First();
using var http = new HttpClient { BaseAddress = new Uri(address) };

// обработчик без типа ресурса: получает управление и видит, что подсунул middleware
Check("/any: код ответа", (int)(await http.GetAsync("/any")).StatusCode, 200);
Check("/any: тип context.Resource", AnyResourceHandler.Resource, "DefaultHttpContext");

// обработчик с ресурсом Order: до него дело не доходит, политика всегда отказывает
Check("/order: код ответа", (int)(await http.GetAsync("/order")).StatusCode, 403);
Check("/order: вызовов ресурсного обработчика", OrderResourceHandler.Calls, 0);

await app.StopAsync();
Console.WriteLine();
Console.WriteLine(failures == 0 ? "итог: всё сошлось" : $"итог: {failures} расхождений");
return failures == 0 ? 0 : 1;

// ── типы, которые использует стенд ───────────────────────────────────────
// требование-маркер: ни полей, ни свойств
class OwnerRequirement : IAuthorizationRequirement { }

class Order
{
    public string OwnerSub { get; set; } = "";
    public decimal Amount { get; set; }
}

class OwnerHandler : AuthorizationHandler<OwnerRequirement, Order>
{
    public static int Calls;

    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context,
        OwnerRequirement requirement, Order resource)
    {
        Calls++;
        if (context.User.IsInRole("admin") || context.User.FindFirst("sub")?.Value == resource.OwnerSub)
            context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

// то же самое, но с данными: порог задаёт политика
class MinimumAmountRequirement : IAuthorizationRequirement
{
    public MinimumAmountRequirement(decimal amount) => Amount = amount;
    public decimal Amount { get; }
}

class MinimumAmountHandler : AuthorizationHandler<MinimumAmountRequirement, Order>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context,
        MinimumAmountRequirement requirement, Order resource)
    {
        if (resource.Amount >= requirement.Amount) context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

// обработчик без типа ресурса: вызывается всегда и может посмотреть, что лежит в контексте
class AnyResourceRequirement : IAuthorizationRequirement { }

class AnyResourceHandler : AuthorizationHandler<AnyResourceRequirement>
{
    public static string Resource = "-";

    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context,
        AnyResourceRequirement requirement)
    {
        Resource = context.Resource?.GetType().Name ?? "null";
        context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

// обработчик с ресурсом: вызывается только если ресурс — Order
class OrderResourceRequirement : IAuthorizationRequirement { }

class OrderResourceHandler : AuthorizationHandler<OrderResourceRequirement, Order>
{
    public static int Calls;

    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context,
        OrderResourceRequirement requirement, Order resource)
    {
        Calls++;
        context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

// схема, которая «аутентифицирует» любого: нужна только чтобы дойти до авторизации
class FakeAuth : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public FakeAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : base(options, logger, encoder) { }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var identity = new ClaimsIdentity(new[] { new Claim("sub", "alice") }, "Fake", "sub", "role");
        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), "Fake")));
    }
}
