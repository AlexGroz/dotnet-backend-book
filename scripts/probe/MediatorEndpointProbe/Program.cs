// Стенд-проверка фрагмента «Разминка» главы pt11: эндпоинт Minimal API с ISender параметром.
using MediatR;                                          // IRequest<T>, IRequestHandler<,>, ISender
using Microsoft.AspNetCore.Builder;                     // WebApplication — минимальный хост
using Microsoft.AspNetCore.Hosting;                     // UseUrls — свободный порт
using Microsoft.AspNetCore.Http;                        // Results, MapPost
using Microsoft.Extensions.DependencyInjection;         // AddMediatR, AddSingleton, GetRequiredService

var builder = WebApplication.CreateBuilder();           // хост и DI
builder.WebHost.UseUrls("http://127.0.0.1:0");          // свободный порт: не конфликтует с другими стендами
builder.Services.AddSingleton<OrderStore>();            // хранилище, которое внедряется в обработчик
builder.Services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(CreateOrderHandler).Assembly)); // обработчики из сборки
var app = builder.Build();                              // собрать приложение
app.MapPost("/orders", async (decimal total, ISender sender, CancellationToken ct) =>  // эндпоинт: ISender — параметр
    Results.Ok(await sender.Send(new CreateOrderCommand(total), ct)));   // медиатор сам найдёт обработчик
await app.StartAsync();                                 // старт Kestrel
var port = new Uri(app.Urls.First()).Port;              // какой порт выдал Kestrel
using var http = new HttpClient();                      // обычный HTTP-клиент
var resp = await http.PostAsync($"http://127.0.0.1:{port}/orders?total=1000", null);  // POST с total=1000
var body = (await resp.Content.ReadAsStringAsync()).Trim('"');        // тело ответа — id заказа
var store = app.Services.GetRequiredService<OrderStore>();            // тот же singleton, что у обработчика
Console.WriteLine($"endpoint: POST /orders?total=1000 -> {(int)resp.StatusCode}, id={body}, сумма={store.LastTotal}");
await app.StopAsync();                                  // погасить хост

public sealed class OrderStore                          // хранилище заказов
{
    private int _next;                                  // следующий id
    public decimal LastTotal { get; private set; }      // сумма последнего заказа (для проверки)
    public int Create(decimal total)                    // создать заказ
    {
        LastTotal = total;                              // запомнить сумму
        return ++_next;                                 // вернуть новый id
    }
}

public sealed record CreateOrderCommand(decimal Total) : IRequest<int>;  // команда: меняет состояние, возвращает id

public sealed class CreateOrderHandler : IRequestHandler<CreateOrderCommand, int>  // обработчик команды
{
    private readonly OrderStore _store;                 // хранилище
    public CreateOrderHandler(OrderStore store) => _store = store;       // зависимость приходит из контейнера
    public Task<int> Handle(CreateOrderCommand request, CancellationToken ct)  // сама операция
        => Task.FromResult(_store.Create(Math.Round(request.Total * 0.9m, 2)));  // скидка ×0.9 и новая строка
}
