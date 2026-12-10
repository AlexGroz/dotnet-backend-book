// Стенд главы 6: контракт потребителя против реального провайдера.
// Потребителю нужны три поля; провайдер отдаёт четыре разных версии ответа.

using System.Text.Json;                                      // разбор контракта и ответов провайдера

var builder = WebApplication.CreateBuilder();                 // хост провайдера
builder.Logging.SetMinimumLevel(LogLevel.Warning);            // без info-логов в выводе стенда
var app = builder.Build();                                    // собираем хост провайдера
app.Urls.Add("http://127.0.0.1:5401");                        // один порт для всех версий

// Тела ответов записаны целиком, как их увидит потребитель: отличие версий видно без запуска
const string V1  = """{"id":1,"total":1500,"currency":"RUB"}""";                  // v1: как ждёт потребитель
const string V1B = """{"id":1,"total":1500,"currency":"RUB","customerId":42}""";   // v1 + новое поле
const string V2  = """{"id":1,"total":1500,"currencyCode":"RUB"}""";               // v2: поле переименовали
const string V3  = """{"id":"1","total":"1500.00","currency":"RUB"}""";            // v3: числа стали строками

app.MapGet("/v1/orders/1", () => Results.Text(V1, "application/json"));    // отдаём v1 как есть
app.MapGet("/v1b/orders/1", () => Results.Text(V1B, "application/json"));  // отдаём v1 + лишнее поле
app.MapGet("/v2/orders/1", () => Results.Text(V2, "application/json"));    // отдаём v2 (переименование)
app.MapGet("/v3/orders/1", () => Results.Text(V3, "application/json"));    // отдаём v3 (смена типов)

await app.StartAsync();                                       // поднимаем провайдера

var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:5401") };   // клиент потребителя
var fails = 0;                                                // счётчик расхождений
var total = 0;                                                // счётчик проверок

// Контракт потребителя — отдельный JSON-файл: он принадлежит потребителю, а не провайдеру
var contractJson = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "consumer-contract.json"));  // файл рядом со сборкой
var fields = JsonDocument.Parse(contractJson).RootElement.GetProperty("fields");   // список ожиданий

// Поле → ожидаемый тип. Dictionary вместо кортежей: значение ищется по имени поля
var contract = new Dictionary<string, string>();              // что именно проверяем
foreach (var field in fields.EnumerateObject())               // по каждому полю из файла контракта
    contract[field.Name] = field.Value.GetString()!;          // "Number"/"String" — как в файле

void Check(string name, bool ok, string got)                   // печать одной проверки
{
    total++;                                                   // ещё одна проверка
    Console.WriteLine((ok ? "ok     | " : "ПРОВАЛ | ") + name + " | " + got);   // строка отчёта
    if (!ok) fails++;                                          // расхождение считаем
}

string? Violation(JsonElement root)                            // причина нарушения или null, если всё хорошо
{
    foreach (var pair in contract)                             // по каждому ожиданию потребителя
    {
        if (!root.TryGetProperty(pair.Key, out var value))     // поля нет — для потребителя это удаление
            return $"нет поля {pair.Key}";                     // причина отказа
        if (value.ValueKind.ToString() != pair.Value)          // тип не тот — это смена типа
            return $"{pair.Key}: ожидался {pair.Value}, пришёл {value.ValueKind}";   // причина отказа
    }
    return null;                                               // нарушения нет
}

// 1) v1: ожидания потребителя выполнены
var body1 = JsonDocument.Parse(await http.GetStringAsync("/v1/orders/1")).RootElement;   // тело ответа v1
var problem = Violation(body1);                                // один вызов: причина или null
Check("v1 проходит контракт", problem is null, problem ?? "нарушений нет");   // ожидаем ok

// 2) новое необязательное поле: контракт не должен ломаться
var body2 = JsonDocument.Parse(await http.GetStringAsync("/v1b/orders/1")).RootElement;  // лишнее поле
problem = Violation(body2);                                    // та же проверка, второй ответ
Check("лишнее поле не ломает контракт", problem is null, problem ?? "нарушений нет");   // ожидаем ok

// 3) переименование поля: для потребителя это удаление
var body3 = JsonDocument.Parse(await http.GetStringAsync("/v2/orders/1")).RootElement;   // currencyCode
problem = Violation(body3);                                    // та же проверка, третий ответ
Check("переименование поля ломает контракт", problem is not null, problem!);   // ожидаем причину

// 4) смена типа: число стало строкой
var body4 = JsonDocument.Parse(await http.GetStringAsync("/v3/orders/1")).RootElement;   // total: "1500.00"
problem = Violation(body4);                                    // та же проверка, четвёртый ответ
Check("смена типа ломает контракт", problem is not null, problem!);   // ожидаем причину

await app.StopAsync();                                        // гасим провайдера
Console.WriteLine($"\nПроверок: {total}, расхождений: {fails}");   // итог
return fails == 0 ? 0 : 1;                                    // код возврата стенда
