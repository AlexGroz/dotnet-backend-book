// Стенд главы 13 «Тестирование микросервисов: компонентные тесты».
//
// Вопросы, на которые отвечает прогон (а не память):
//   1. Поднимается ли сервис целиком через WebApplicationFactory прямо в памяти (без порта).
//   2. Ходит ли он при этом в настоящие PostgreSQL и RabbitMQ, поднятые Testcontainers.
//   3. Что видно в базе и брокере после успешного запроса.
//   4. Что происходит с базой и очередью, когда запрос отклонён валидацией.
//
// Важно: стенд — обычный класс с Main (без top-level statements), иначе WebApplicationFactory<Program>
// нашёл бы собственный Program теста и запустил прогон рекурсивно.

using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using RabbitMQ.Client;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;

namespace ComponentTestProbe;                                                      // свой namespace: не перекрываем Program сервиса

internal static class Runner                                                       // явный класс с Main
{
    private static int _failures;                                                  // счётчик расхождений
    private static int _checks;                                                    // счётчик проверок

    private static void Check(string name, bool ok, string details)                // печать одной проверки
    {
        Console.WriteLine((ok ? "ok    " : "ПРОВАЛ") + " | " + name + " | " + details);   // строка результата
        _checks++;                                                                 // ещё одна проверка
        if (!ok) _failures++;                                                      // расхождение запоминаем
    }

    private static async Task<long> RowsAsync(string db, int id)                   // что реально лежит в базе контейнера
    {
        await using var conn = new NpgsqlConnection(db);                           // соединение снаружи, в обход сервиса
        await conn.OpenAsync();                                                    // открыли
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM orders WHERE id = @id", conn);   // ищем строку
        cmd.Parameters.AddWithValue("id", id);                                     // параметр
        return (long)(await cmd.ExecuteScalarAsync() ?? -1L);                      // нашли или нет
    }

    private static async Task<List<string>> DrainQueueAsync(string amqp)           // забрать все события из очереди брокера
    {
        var result = new List<string>();                                           // что нашли в очереди
        await using var conn = await new ConnectionFactory { Uri = new Uri(amqp) }.CreateConnectionAsync();   // соединение к брокеру
        await using var channel = await conn.CreateChannelAsync();                 // канал
        while (true)                                                               // читаем, пока очередь не опустеет
        {
            var got = await channel.BasicGetAsync("orders.created", autoAck: true);   // очередное сообщение с подтверждением
            if (got is null) break;                                                // пусто — всё забрали
            result.Add(System.Text.Encoding.UTF8.GetString(got.Body.Span.ToArray()));   // тело сообщения строкой
        }
        return result;                                                             // список тел
    }

    public static async Task<int> Main()                                           // точка входа стенда
    {
        // --- окружение теста: настоящие база и брокер в контейнерах (Testcontainers) ---
        await using var postgres = new PostgreSqlBuilder().WithImage("postgres:16").Build();   // настоящий PostgreSQL 16
        await postgres.StartAsync();                                               // подняли контейнер
        await using var rabbit = new RabbitMqBuilder().WithImage("rabbitmq:3.13-management").Build();   // настоящий RabbitMQ
        await rabbit.StartAsync();                                                 // подняли контейнер

        // --- система под тестом: сервис целиком, в памяти, с настройками на контейнеры ---
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Db", postgres.GetConnectionString());              // строка подключения к контейнеру с базой
            builder.UseSetting("Rabbit", rabbit.GetConnectionString());            // адрес контейнера с брокером
        });
        using var client = factory.CreateClient();                                 // HttpClient в память сервиса, без порта
        Check("WebApplicationFactory поднял сервис в памяти", client.BaseAddress is not null, client.BaseAddress?.ToString() ?? "null");


        // --- 1. Окружение настоящее: версия PostgreSQL из контейнера ---
        await using (var conn = new NpgsqlConnection(postgres.GetConnectionString()))   // соединение с контейнером снаружи
        {
            await conn.OpenAsync();                                                // открыли
            await using var ver = new NpgsqlCommand("SELECT version()", conn);     // версия сервера
            var version = (string)(await ver.ExecuteScalarAsync() ?? "");          // строка версии
            Check("база — настоящий PostgreSQL 16 в контейнере", version.Contains("PostgreSQL 16"), version.Split(',')[0]);
        }

        // --- 2. Успешный запрос: строка в базе и событие в брокере ---
        var first = await client.PostAsJsonAsync("/orders", new { id = 1, amount = 100 });   // POST /orders
        Check("POST /orders отвечает 201", first.StatusCode == HttpStatusCode.Created, ((int)first.StatusCode).ToString());
        Check("строка заказа в базе контейнера", await RowsAsync(postgres.GetConnectionString(), 1) == 1,
            $"строк с id = 1: {await RowsAsync(postgres.GetConnectionString(), 1)}");
        var events = await DrainQueueAsync(rabbit.GetConnectionString());          // что легло в очередь
        Check("событие заказа в очереди брокера",
            events.Count == 1 && events[0].Contains("\"id\":1") && events[0].Contains("\"amount\":100"),
            events.Count == 0 ? "очередь пуста" : events[0]);

        var read = await client.GetAsync("/orders/1");                             // читаем заказ через API
        var readBody = await read.Content.ReadAsStringAsync();                     // тело ответа
        Check("GET /orders/1 читает ту же строку", read.StatusCode == HttpStatusCode.OK && readBody.Contains("100"), $"{read.StatusCode}: {readBody}");

        // --- 3. Второй заказ: по строке и событию на каждый ---
        var second = await client.PostAsJsonAsync("/orders", new { id = 2, amount = 200 });   // второй заказ
        var secondEvents = await DrainQueueAsync(rabbit.GetConnectionString());    // и его событие
        Check("второй заказ: строка в базе и событие в очереди",
            second.StatusCode == HttpStatusCode.Created && await RowsAsync(postgres.GetConnectionString(), 2) == 1
            && secondEvents.Count == 1 && secondEvents[0].Contains("\"id\":2"),
            $"статус {second.StatusCode}, событий {secondEvents.Count}");

        // --- 4. Отклонённый запрос: ни строки, ни события ---
        var invalid = await client.PostAsJsonAsync("/orders", new { id = 3, amount = -5 });   // сумма отрицательная
        var afterInvalid = await DrainQueueAsync(rabbit.GetConnectionString());    // очередь после отказа
        Check("валидация: 400 и никаких следов",
            invalid.StatusCode == HttpStatusCode.BadRequest
            && await RowsAsync(postgres.GetConnectionString(), 3) == 0 && afterInvalid.Count == 0,
            $"{invalid.StatusCode}, строк {await RowsAsync(postgres.GetConnectionString(), 3)}, событий {afterInvalid.Count}");

        Console.WriteLine($"Проверок: {_checks}, расхождений: {_failures}");        // итог прогона
        return _failures == 0 ? 0 : 1;                                             // код возврата
    }
}
