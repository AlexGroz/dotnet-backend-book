// Общее шасси сервисов (глава 14 «Шасси микросервиса и внешняя конфигурация»).
// Каждый сервис вызывает два метода — и получает одинаковые логи, трассировку, health-пробы и ретраи,
// не копируя эту обвязку в свой Program.cs.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Chassis;

public static class ServiceDefaults
{
    public static IHostApplicationBuilder AddServiceDefaults(this IHostApplicationBuilder builder)   // то, что зовёт каждый сервис
    {
        builder.Services.AddHealthChecks()                                         // health-пробы из шасси
            .AddCheck("self", () => HealthCheckResult.Healthy("процесс отвечает"));   // liveness: процесс жив

        builder.Services.AddHttpClient("standard")                                 // «стандартный» HttpClient из шасси
            .AddStandardResilienceHandler(o =>                                     // промышленный набор ретраев (Polly под капотом)
            {
                o.Retry.MaxRetryAttempts = 3;                                      // три повтора при 5xx
                o.Retry.Delay = TimeSpan.FromMilliseconds(50);                     // короткая пауза между попытками
                o.Retry.BackoffType = Polly.DelayBackoffType.Constant;             // без роста паузы — чтобы стенд был быстрым
                o.AttemptTimeout.Timeout = TimeSpan.FromSeconds(2);                // таймаут одной попытки
                o.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(10);          // общий таймаут на все попытки
            });

        builder.Services.AddOpenTelemetry()                                        // трассировка из шасси
            .WithTracing(tracing => tracing                                        // только спаны
                .ConfigureResource(r => r.AddService(                              // имя сервиса — из конфигурации
                    builder.Configuration["ServiceName"] ?? "service"))
                .AddSource("chassis")                                              // свой источник сервиса
                .AddAspNetCoreInstrumentation()                                    // входящие HTTP-запросы
                .AddHttpClientInstrumentation());                                  // исходящие HTTP-вызовы

        return builder;                                                            // продолжение цепочки builder
    }

    public static WebApplication MapServiceDefaults(this WebApplication app)       // общие эндпоинты из шасси
    {
        app.MapHealthChecks("/health/live");                                       // проба жизни — одинаковая у всех
        return app;                                                                // продолжаем настройку маршрутов
    }
}
