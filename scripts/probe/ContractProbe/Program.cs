// Стенд главы 6: контракт потребителя против реального провайдера.
// Потребителю нужны три поля; провайдер отдаёт четыре разных версии ответа.

using System.Text.Json;                                      // разбор ответа провайдера

var builder = WebApplication.CreateBuilder();                 // хост провайдера
builder.Logging.SetMinimumLevel(LogLevel.Warning);            // без info-логов в выводе стенда
var app = builder.Build();
app.Urls.Add("http://127.0.0.1:5401");                        // один порт для всех версий

// v1: то, на что рассчитывает потребитель
app.MapGet("/v1/orders/1", () => Results.Json(new { id = 1, total = 1500m, currency = "RUB" }));   // три поля
// v1 + новое необязательное поле: контракт должен пережить
app.MapGet("/v1b/orders/1", () => Results.Json(new { id = 1, total = 1500m, currency = "RUB", customerId = 42 }));
// v2: поле переименовали — для потребителя это удаление
app.MapGet("/v2/orders/1", () => Results.Json(new { id = 1, total = 1500m, currencyCode = "RUB" }));
// v3: типы поменяли — число стало строкой
app.MapGet("/v3/orders/1", () => Results.Json(new { id = "1", total = "1500.00", currency = "RUB" }));

await app.StartAsync();                                       // поднимаем провайдера

var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:5401") };   // клиент потребителя
var fails = 0;                                                // счётчик расхождений
var total = 0;                                                // счётчик проверок

// контракт потребителя: что мобильному приложению нужно и какого типа
var contract = new (string Field, JsonValueKind Kind)[]
{
    ("id", JsonValueKind.Number),                             // id — число
    ("total", JsonValueKind.Number),                          // сумма — число
    ("currency", JsonValueKind.String),                       // валюта — строка
};

void Check(string name, bool ok, string got)                   // печать одной проверки
{
    total++;                                                   // ещё одна проверка
    Console.WriteLine((ok ? "ok     | " : "ПРОВАЛ | ") + name + " | " + got);   // строка отчёта
    if (!ok) fails++;                                          // расхождение считаем
}

string? Violation(JsonElement root)                            // что именно нарушено
{
    foreach (var (field, kind) in contract)                    // по каждому ожиданию потребителя
    {
        if (!root.TryGetProperty(field, out var value))        // поля нет — это удаление
            return $"нет поля {field}";                        // причина отказа
        if (value.ValueKind != kind)                           // тип не тот — это смена типа
            return $"{field}: ожидался {kind}, пришёл {value.ValueKind}";   // причина отказа
    }
    return null;                                               // нарушения нет
}

// 1) v1: ожидания потребителя выполнены
var doc1 = JsonDocument.Parse(await http.GetStringAsync("/v1/orders/1"));   // ответ провайдера
Check("v1 проходит контракт", Violation(doc1.RootElement) is null, Violation(doc1.RootElement) ?? "нарушений нет");

// 2) новое необязательное поле: контракт не должен ломаться
var doc2 = JsonDocument.Parse(await http.GetStringAsync("/v1b/orders/1"));  // ответ с лишним полем
Check("лишнее поле не ломает контракт", Violation(doc2.RootElement) is null, Violation(doc2.RootElement) ?? "нарушений нет");

// 3) переименование поля: для потребителя это удаление
var doc3 = JsonDocument.Parse(await http.GetStringAsync("/v2/orders/1"));   // currency -> currencyCode
Check("переименование поля ломает контракт", Violation(doc3.RootElement) is not null, Violation(doc3.RootElement)!);

// 4) смена типа: число стало строкой
var doc4 = JsonDocument.Parse(await http.GetStringAsync("/v3/orders/1"));   // total: "1500.00"
Check("смена типа ломает контракт", Violation(doc4.RootElement) is not null, Violation(doc4.RootElement)!);

await app.StopAsync();                                        // гасим провайдера
Console.WriteLine($"\nПроверок: {total}, расхождений: {fails}");   // итог
return fails == 0 ? 0 : 1;                                    // код возврата стенда
