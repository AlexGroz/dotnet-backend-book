// Сервис заказов — «система под тестом» для компонентного теста (глава 13 «Тестирование микросервисов»).
// Один запрос POST /orders делает две вещи: пишет строку в PostgreSQL и публикует событие в RabbitMQ.

using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using RabbitMQ.Client;

var builder = WebApplication.CreateBuilder(args);                      // обычный минимальный API
builder.Logging.ClearProviders();                                     // логи хоста в тесте не нужны
var db = builder.Configuration["Db"]                                  // строка подключения к базе (из настроек теста)
         ?? "Host=localhost;Username=postgres;Password=postgres;Database=postgres";   // значение по умолчанию
var rabbitUri = builder.Configuration["Rabbit"]                       // адрес брокера (из настроек теста)
         ?? "amqp://guest:guest@localhost:5672";                      // значение по умолчанию

await using (var conn = new NpgsqlConnection(db))                      // на старте готовим схему
{
    await conn.OpenAsync();                                           // подключились к базе
    await using var create = new NpgsqlCommand(
        "CREATE TABLE IF NOT EXISTS orders(id int PRIMARY KEY, amount int NOT NULL)", conn);   // таблица заказов
    await create.ExecuteNonQueryAsync();                              // создали, если её ещё нет
}

await using (var conn = await new ConnectionFactory { Uri = new Uri(rabbitUri) }.CreateConnectionAsync())   // брокер
{
    await using var channel = await conn.CreateChannelAsync();        // канал
    await channel.QueueDeclareAsync("orders.created", durable: true, exclusive: false, autoDelete: false);   // очередь событий
}

var app = builder.Build();                                            // собрали приложение

app.MapPost("/orders", async (CreateOrderRequest request) =>          // оформление заказа
{
    if (request.Id <= 0 || request.Amount <= 0)                       // простая валидация
    {
        return Results.BadRequest(new { error = "id и amount должны быть больше нуля" });   // 400
    }
    await using var conn = new NpgsqlConnection(db);                  // соединение к PostgreSQL
    await conn.OpenAsync();                                           // открыли
    await using (var insert = new NpgsqlCommand("INSERT INTO orders(id, amount) VALUES (@id, @amount)", conn))
    {
        insert.Parameters.AddWithValue("id", request.Id);             // ключ заказа
        insert.Parameters.AddWithValue("amount", request.Amount);     // сумма
        await insert.ExecuteNonQueryAsync();                          // записали строку
    }
    var payload = JsonSerializer.SerializeToUtf8Bytes(new { id = request.Id, amount = request.Amount });   // тело события
    await using var broker = await new ConnectionFactory { Uri = new Uri(rabbitUri) }.CreateConnectionAsync();   // брокер
    await using var channel = await broker.CreateChannelAsync();      // канал
    await channel.BasicPublishAsync(exchange: string.Empty, routingKey: "orders.created", body: payload);   // опубликовали событие
    return Results.Created($"/orders/{request.Id}", new { id = request.Id });   // 201 и ссылка на заказ
});

app.MapGet("/orders/{id:int}", async (int id) =>                      // чтение заказа
{
    await using var conn = new NpgsqlConnection(db);                  // соединение
    await conn.OpenAsync();                                           // открыли
    await using var select = new NpgsqlCommand("SELECT amount FROM orders WHERE id = @id", conn);   // ищем строку
    select.Parameters.AddWithValue("id", id);                         // параметр
    var amount = await select.ExecuteScalarAsync();                   // сумма или null
    return amount is null ? Results.NotFound() : Results.Ok(new { id, amount = (int)amount });   // 404 или 200
});

await app.RunAsync();                                                 // работаем, пока не остановят

public sealed record CreateOrderRequest(int Id, int Amount);          // тело запроса POST /orders

public partial class Program;                                         // точка входа — её находит WebApplicationFactory
