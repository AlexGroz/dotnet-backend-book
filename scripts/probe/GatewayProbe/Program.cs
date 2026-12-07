using Yarp.ReverseProxy.Configuration;   // RouteConfig, ClusterConfig, DestinationConfig

// Три хоста в одном процессе: два «сервиса» и шлюз перед ними.
static WebApplication Backend(string name, string url)
{
    var b = WebApplication.CreateBuilder();                    // билдер бэкенда
    b.WebHost.UseUrls(url);                                    // порт бэкенда
    var app = b.Build();                                       // собираем хост сервиса
    // ловим любой путь: сервис отвечает тем, что видит
    app.MapGet("/{**path}", (HttpContext ctx, string? path) => Results.Json(new
    {
        service = name,                                        // кто ответил
        path = "/" + (path ?? ""),                             // какой путь дошёл до сервиса
        xfh = ctx.Request.Headers["X-Forwarded-Host"].ToString(),   // добавил ли шлюз заголовки
        xfp = ctx.Request.Headers["X-Forwarded-Proto"].ToString(),  // схема исходного запроса
    }));
    return app;                                                // отдаём готовый хост
}

var orders = Backend("orders", "http://127.0.0.1:5301");        // сервис заказов
var payments = Backend("payments", "http://127.0.0.1:5302");    // сервис платежей

var gb = WebApplication.CreateBuilder();                        // билдер шлюза
gb.WebHost.UseUrls("http://127.0.0.1:5300");                    // единственный публичный порт
gb.Services.AddReverseProxy().LoadFromMemory(                   // конфигурация маршрутов и кластеров
    new[]
    {
        // /orders/** → сервис заказов, префикс /orders убираем
        new RouteConfig
        {
            RouteId = "orders",                                 // имя маршрута
            ClusterId = "orders",                               // куда ведём
            Match = new RouteMatch { Path = "/orders/{**catch-all}" },   // что ловим
            Transforms = new[] { new Dictionary<string, string> { ["PathRemovePrefix"] = "/orders" } },  // снять префикс
        },
        // /payments/** → сервис платежей, префикс тоже убираем
        new RouteConfig
        {
            RouteId = "payments",                               // имя маршрута
            ClusterId = "payments",                             // куда ведём
            Match = new RouteMatch { Path = "/payments/{**catch-all}" },  // что ловим
            Transforms = new[] { new Dictionary<string, string> { ["PathRemovePrefix"] = "/payments" } }, // снять префикс
        },
        // третий маршрут ведёт в никуда: смотрим, что увидит клиент
        new RouteConfig
        {
            RouteId = "broken",                                 // имя маршрута
            ClusterId = "broken",                               // кластер без живых экземпляров
            Match = new RouteMatch { Path = "/broken/{**catch-all}" },   // что ловим
        },
    },
    new[]
    {
        // кластер заказов: один адрес (в проде их несколько)
        new ClusterConfig
        {
            ClusterId = "orders",                               // имя кластера
            Destinations = new Dictionary<string, DestinationConfig>
            {
                ["d1"] = new DestinationConfig { Address = "http://127.0.0.1:5301/" },   // адрес экземпляра
            },
        },
        // кластер платежей
        new ClusterConfig
        {
            ClusterId = "payments",                             // имя кластера
            Destinations = new Dictionary<string, DestinationConfig>
            {
                ["d1"] = new DestinationConfig { Address = "http://127.0.0.1:5302/" },   // адрес экземпляра
            },
        },
        // кластер, у которого нет живого экземпляра
        new ClusterConfig
        {
            ClusterId = "broken",                               // имя кластера
            Destinations = new Dictionary<string, DestinationConfig>
            {
                ["d1"] = new DestinationConfig { Address = "http://127.0.0.1:5399/" },   // порт, где никто не слушает
            },
        },
    });

var gateway = gb.Build();                                       // собираем хост шлюза
gateway.MapReverseProxy();                                      // включаем проксирование

// запускаем все три хоста и ждём
await Task.WhenAll(orders.RunAsync(), payments.RunAsync(), gateway.RunAsync());
