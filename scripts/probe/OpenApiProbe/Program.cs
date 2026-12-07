using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;   // Ok<T>, Created<T>, ProblemHttpResult
using Microsoft.OpenApi.Models;                // OpenApiInfo

Console.WriteLine("== точка входа выполнилась");   // проверяем, запускается ли код при генерации

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    // два документа из одного приложения: публичный и админский
    c.SwaggerDoc("public", new OpenApiInfo { Title = "Orders API", Version = "v1" });
    c.SwaggerDoc("admin", new OpenApiInfo { Title = "Orders Admin", Version = "v1" });
    c.MapType<decimal>(() => new OpenApiSchema { Type = "number", Format = "decimal" });
    // какой эндпоинт в какой документ: по тегу
    c.DocInclusionPredicate((doc, api) =>
        api.GroupName == null || api.GroupName == "public" ? doc == "public" : doc == "admin");
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "JWT"
    });
});
var app = builder.Build();

var orders = new List<Order> { new(1, 1500m, "RUB", 42, DateTime.UtcNow) };

// правильно: customerId берём из токена, а не из тела; повтор запроса — по Idempotency-Key
app.MapPost("/api/v1/orders", Results<Created<Order>, ProblemHttpResult> (
        OrderCreate req, ClaimsPrincipal user, [Microsoft.AspNetCore.Mvc.FromHeader(Name = "Idempotency-Key")] string? key) =>
    {
        var customerId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier) ?? "0");
        var order = new Order(orders.Count + 1, req.Total, req.Currency ?? "RUB", customerId, DateTime.UtcNow);
        orders.Add(order);
        return TypedResults.Created($"/api/v1/orders/{order.Id}", order);
    })
   .WithName("CreateOrder")
   .WithSummary("Создаёт заказ");

app.MapGet("/api/v1/orders/{id:int}", Results<Ok<Order>, ProblemHttpResult> (int id) =>
        orders.FirstOrDefault(o => o.Id == id) is { } order
            ? TypedResults.Ok(order)
            : TypedResults.Problem(statusCode: 404, title: "Заказа нет"))
   .WithName("GetOrder")
   .WithSummary("Заказ по идентификатору")
   .ProducesProblem(404);

app.Run();

public sealed record Order(int Id, decimal Total, string? Currency, int CustomerId, DateTime CreatedAt);
public sealed record OrderCreate(decimal Total, string? Currency);
