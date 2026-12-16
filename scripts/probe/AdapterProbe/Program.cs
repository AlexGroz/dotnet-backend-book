// Стенд главы «Адаптер»: перевод чужого SDK в наш порт (типы, формат суммы, модель ошибок, отмена),
// композиция против наследования, DI-регистрация с декоратором поверх адаптера и потоковый адаптер.
// Каждая проверка печатает "ok | что проверяли | что получилось"; расхождение меняет код возврата.
using System.Diagnostics;                               // Stopwatch: тайминги потокового адаптера
using System.Globalization;                             // CultureInfo: InvariantCulture против ru-RU
using System.Runtime.CompilerServices;                  // EnumeratorCancellation: токен в async-итераторе
using System.Text;                                      // Encoding: байты для StreamReader
using Microsoft.Extensions.DependencyInjection;         // ServiceCollection, BuildServiceProvider, GetRequiredService
using Scrutor;                                          // Decorate: декоратор поверх адаптера

var fail = 0;                                           // сколько проверок не сошлось
var total = 0;                                          // сколько проверок всего
void Check(string name, bool ok, string got)            // единый формат вывода любой проверки
{
    total++;                                            // ещё одна проверка
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} | {name} | {got}"); // печатаем результат строкой
    if (!ok) fail++;                                    // расхождение попадёт в код возврата
}

Console.WriteLine("== чужой SDK и наш порт: перевод типов, формата, ошибок ==");

var sdk = new LegacyPaymentSdk();                       // экземпляр SDK, который нельзя менять
var gateway = new LegacyPaymentAdapter(sdk);            // приложение видит только IPaymentGateway

var ok = await gateway.PayAsync(new PaymentRequest(1499m, "EUR"), CancellationToken.None); // обычная оплата
Check("успех: Success=True и номер транзакции в нашем формате", // перевод int из SDK в TX-1001
    ok.Success && ok.TransactionId == "TX-1001" && ok.ErrorCode is null, // ожидаемый результат
    $"Success={ok.Success} txn={ok.TransactionId} code={ok.ErrorCode ?? "null"}"); // фактический результат

Check("decimal → string в формате SDK: ровно два знака и точка", // формат "0.00" с InvariantCulture
    sdk.LastAmount == "1499.00",                        // что реально получил SDK
    $"SDK получил: {sdk.LastAmount}");                  // фактическая строка

var ru = CultureInfo.GetCultureInfo("ru-RU");           // русская культура: разделитель запятая
Check("без InvariantCulture сумма уехала бы как 1499,00", // почему InvariantCulture обязателен
    ru.NumberFormat.NumberDecimalSeparator == "," && 1499m.ToString("0.00", ru) == "1499,00", // ru-RU даёт запятую
    1499m.ToString("0.00", ru));                        // фактическая строка в ru-RU

var before = sdk.Calls;                                 // сколько раз SDK вызывали до отказа
var bad = await gateway.PayAsync(new PaymentRequest(10m, "XXX"), CancellationToken.None); // неизвестная валюта
Check("отказ SDK: Success=False, код в нашем типе, без исключения", // ошибка через out → PaymentResult
    !bad.Success && bad.ErrorCode == "unsupported_currency" && sdk.Calls == before + 1, // SDK вызван ровно один раз
    $"Success={bad.Success} code={bad.ErrorCode}");     // фактический результат

var ready = gateway.PayAsync(new PaymentRequest(5m, "EUR"), CancellationToken.None); // Task без async/await
Check("Task.FromResult: Task уже завершён до await",    // синхронный SDK не создаёт поток
    ready.IsCompleted && (await ready).Success,         // завершён сразу и успешен
    $"IsCompleted={ready.IsCompleted}");                // фактический признак

using var cts = new CancellationTokenSource();          // источник отмены
cts.Cancel();                                           // отменяем заранее
Task<PaymentResult>? cancelled = null;                  // сюда попадёт Task, только если метод его вернул
var mode = "нет исключения";                            // как поведёт себя вызов
before = sdk.Calls;                                     // счётчик вызовов SDK до отменённого вызова
try
{
    cancelled = gateway.PayAsync(new PaymentRequest(10m, "EUR"), cts.Token); // вызов с отменённым токеном
    mode = "вернулся Task";                             // значит, исключение будет только при await
    await cancelled;                                    // дошли бы сюда — значит, отмена не сработала
}
catch (OperationCanceledException)                      // ожидаемое исключение
{
    mode = cancelled is null ? "throw до получения Task" : "throw при await"; // где именно оно прилетело
}
Check("отмена: исключение синхронное, SDK не вызван",   // ThrowIfCancellationRequested до _sdk.Charge
    mode == "throw до получения Task" && sdk.Calls == before, // Task не вернулся, вызовов SDK нет
    $"{mode}, вызовов SDK: {sdk.Calls - before}");      // фактическое поведение

Check("код ошибки SDK → наш enum, незнакомый код → Unknown", // маппинг защищает от переименований в SDK
    PaymentFailureMapper.Map(null) == PaymentFailure.None
    && PaymentFailureMapper.Map("card_declined") == PaymentFailure.CardDeclined
    && PaymentFailureMapper.Map("new_code_from_v11") == PaymentFailure.Unknown, // подрядчик добавил новый код
    $"{PaymentFailureMapper.Map(null)}, {PaymentFailureMapper.Map("card_declined")}, {PaymentFailureMapper.Map("new_code_from_v11")}"); // фактические значения

Console.WriteLine("== наследование против композиции ==");

var refund = new LegacyRefundAdapter(new LegacyRefundSdk()); // композиция: SDK внутри поля
Check("композиция: Refund(500m) → R-77 через чужой MakeRefund", // адаптер переименовывает вызов
    refund.Refund(500m) == "R-77",                      // ожидаемый ответ SDK
    refund.Refund(500m));                               // фактический ответ

Check("LegacyRefundSdk закрыт: наследование невозможно (CS0509)", // sealed — только композиция
    typeof(LegacyRefundSdk).IsSealed,                   // проверяем флаг типа
    $"IsSealed={typeof(LegacyRefundSdk).IsSealed}");    // фактическое значение

var report = new LegacyReportAdapter();                 // наследование: адаптер сам является SDK
Check("наследование: GetReport(42) → report(42 rows)",  // не sealed класс можно унаследовать
    report.GetReport(42) == "report(42 rows)" && report is LegacyReportSdk, // и привести к типу SDK
    $"{report.GetReport(42)}, is LegacyReportSdk={report is LegacyReportSdk}"); // фактический результат

Console.WriteLine("== DI: адаптер и декоратор поверх него ==");

var services = new ServiceCollection();                 // минимальный контейнер
services.AddSingleton<LegacyPaymentSdk>();              // чужой SDK — один на приложение
services.AddSingleton<IPaymentGateway, LegacyPaymentAdapter>(); // интерфейс → адаптер
using var provider = services.BuildServiceProvider();   // собираем контейнер
var resolved = provider.GetRequiredService<IPaymentGateway>(); // приложение просит порт
Check("DI: за IPaymentGateway стоит LegacyPaymentAdapter", // наружу чужой тип не виден
    resolved.GetType().Name == "LegacyPaymentAdapter",  // фактический тип
    resolved.GetType().Name);                           // печатаем имя типа
Check("DI: singleton — тот же экземпляр на каждый запрос", // SDK держит соединения, его нельзя пересоздавать
    ReferenceEquals(provider.GetRequiredService<IPaymentGateway>(), resolved), // два резолва — один объект
    $"тот же экземпляр: {ReferenceEquals(provider.GetRequiredService<IPaymentGateway>(), resolved)}"); // факт

var log = new List<string>();                           // журнал декоратора: видно порядок вызовов
var decorated = new ServiceCollection();                // второй контейнер — с декоратором
decorated.AddSingleton(log);                            // журнал как singleton
decorated.AddSingleton<LegacyPaymentSdk>();             // тот же чужой SDK
decorated.AddSingleton<IPaymentGateway, LegacyPaymentAdapter>(); // сначала регистрируем адаптер
decorated.Decorate<IPaymentGateway, LoggingPaymentGateway>(); // Scrutor оборачивает адаптер декоратором
using var decoratedProvider = decorated.BuildServiceProvider(); // собираем второй контейнер
var decoratedGateway = decoratedProvider.GetRequiredService<IPaymentGateway>(); // просим порт
await decoratedGateway.PayAsync(new PaymentRequest(1m, "EUR"), CancellationToken.None); // один платёж
Check("Scrutor Decorate: снаружи декоратор, внутри адаптер → SDK", // адаптер переводит, декоратор добавляет лог
    decoratedGateway.GetType().Name == "LoggingPaymentGateway"
    && string.Join(" > ", log) == "log:1.00 EUR",      // журнал записан декоратором до вызова адаптера
    $"{decoratedGateway.GetType().Name}: {string.Join(" > ", log)}"); // фактические тип и журнал
Check("вызов через декоратор дошёл до SDK через адаптер", // Decorate оборачивает существующую регистрацию
    decoratedProvider.GetRequiredService<LegacyPaymentSdk>().Calls == 1
    && decoratedProvider.GetRequiredService<LegacyPaymentSdk>().LastAmount == "1.00", // SDK вызван один раз с суммой строкой
    $"Calls={decoratedProvider.GetRequiredService<LegacyPaymentSdk>().Calls}, LastAmount={decoratedProvider.GetRequiredService<LegacyPaymentSdk>().LastAmount}"); // факт

Console.WriteLine("== потоковый адаптер: IEnumerable → IAsyncEnumerable ==");

var sw = Stopwatch.StartNew();                          // таймер, чтобы паузы были видны
var stamps = new List<long>();                          // когда пришёл каждый элемент
await foreach (var item in AsyncEnumerableAdapter.ToAsync(new[] { "a", "b", "c" }, CancellationToken.None)) // потребитель не знает про адаптер
    stamps.Add(sw.ElapsedMilliseconds);                 // фиксируем момент получения элемента
Check("элементы приходят по одному, с шагом ~50 мс",    // сначала первый результат, потом остальные
    stamps.Count == 3 && stamps[0] < 120 && stamps[2] - stamps[0] >= 90, // первый быстро, между первым и третьим ~100 мс
    $"мс: {string.Join(", ", stamps)}");                // фактические тайминги

using var cancelCts = new CancellationTokenSource(60);  // отменяем через 60 мс после старта
var read = 0;                                           // сколько элементов успели получить
var cancelledMidway = false;                            // поймали ли отмену
try
{
    await foreach (var item in AsyncEnumerableAdapter.ToAsync(new[] { "a", "b", "c" }, CancellationToken.None)
                       .WithCancellation(cancelCts.Token)) // токен приходит через WithCancellation
    {
        read++;                                         // считаем полученные элементы
    }
}
catch (OperationCanceledException)                      // отмена поймана ожидаемо
{
    cancelledMidway = true;                             // зафиксировали отмену
}
Check("WithCancellation + [EnumeratorCancellation] доходят до итератора", // без атрибута токен был бы «unconsumed»
    cancelledMidway && read < 3,                        // источник не дочитан до конца
    $"отменено={cancelledMidway}, прочитано элементов: {read}"); // фактические значения

Check("обратный адаптер: ToBlockingEnumerable() есть в .NET 8", // синхронное чтение асинхронного источника
    AsyncEnumerableAdapter.ToAsync(new[] { "a", "b" }, CancellationToken.None).ToBlockingEnumerable().Count() == 2, // два элемента
    "2 элемента");                                      // фактическое число элементов

Console.WriteLine("== BCL: адаптер, который уже в библиотеке ==");

using var bytes = new MemoryStream(Encoding.UTF8.GetBytes("первая\nвторая\n")); // байтовый источник
using var reader = new StreamReader(bytes);             // TextReader поверх Stream
var lines = new[] { reader.ReadLine(), reader.ReadLine() }; // читаем строки, не байты
Check("StreamReader: байтовый Stream → текстовый TextReader", // тот же поток под адаптером
    lines[0] == "первая" && lines[1] == "вторая" && ReferenceEquals(reader.BaseStream, bytes), // строки и исходный поток
    string.Join(" / ", lines));                         // фактические строки

Console.WriteLine($"\nитог: {total - fail} из {total} проверок сошлись"); // сводка прогона
return fail == 0 ? 0 : 1;                               // ненулевой код возврата при расхождении

sealed record PaymentRequest(decimal Amount, string Currency);                     // запрос в наших терминах
sealed record PaymentResult(bool Success, string? TransactionId, string? ErrorCode); // результат в наших терминах

interface IPaymentGateway                                                          // наш порт: типов SDK в подписи нет
{
    Task<PaymentResult> PayAsync(PaymentRequest request, CancellationToken ct);    // асинхронная сигнатура с токеном
}

interface IRefundService                                                           // порт возвратов
{
    string Refund(decimal amount);                                                 // возврат по сумме
}

interface IReportService                                                           // порт отчётов
{
    string GetReport(int rows);                                                    // отчёт по числу строк
}

enum PaymentFailure                                                                // наши коды ошибок вместо строк SDK
{
    None, InsufficientFunds, CardDeclined, UnsupportedCurrency, Unknown            // None — ошибки не было
}

static class PaymentFailureMapper                                                  // перевод кода SDK → наш enum
{
    public static PaymentFailure Map(string? code) => code switch                  // разбор строки SDK
    {
        null => PaymentFailure.None,                                               // ошибки не было
        "insufficient_funds" => PaymentFailure.InsufficientFunds,                  // не хватило денег
        "card_declined" => PaymentFailure.CardDeclined,                            // карта отклонена
        "unsupported_currency" => PaymentFailure.UnsupportedCurrency,              // валюта не поддерживается
        _ => PaymentFailure.Unknown                                                // новый код от подрядчика
    };
}

sealed class LegacyPaymentSdk                                                      // чужой SDK: sealed, синхронный
{
    private int _seq = 1000;                                                       // счётчик номеров транзакций
    public int Calls { get; private set; }                                         // сколько раз SDK вызывали всего
    public string? LastAmount { get; private set; }                                // последняя сумма строкой
    public int Charge(string amount, string currency, out string? error)           // сумма строкой, ошибка через out
    {
        error = null;                                                              // по умолчанию ошибки нет
        Calls++;                                                                   // фиксируем факт вызова
        LastAmount = amount;                                                       // запоминаем, что пришло
        if (decimal.Parse(amount, CultureInfo.InvariantCulture) <= 0) { error = "invalid_amount"; return 0; } // сумма ≤ 0 — отказ
        if (currency == "XXX") { error = "unsupported_currency"; return 0; }       // неизвестная валюта — отказ
        return ++_seq;                                                             // номер транзакции
    }
}

sealed class LegacyPaymentAdapter : IPaymentGateway                                // адаптер: композиция
{
    private readonly LegacyPaymentSdk _sdk;                                        // чужой тип спрятан внутрь
    public LegacyPaymentAdapter(LegacyPaymentSdk sdk) => _sdk = sdk;               // SDK приходит снаружи
    public Task<PaymentResult> PayAsync(PaymentRequest request, CancellationToken ct) // наша сигнатура
    {
        ct.ThrowIfCancellationRequested();                                         // отмена проверяется до вызова SDK
        var amount = request.Amount.ToString("0.00", CultureInfo.InvariantCulture); // decimal → строка с точкой
        var id = _sdk.Charge(amount, request.Currency, out var error);             // единственный вызов чужого кода
        return Task.FromResult(error is null                                       // синхронный ответ в готовый Task
            ? new PaymentResult(true, $"TX-{id}", null)                            // успех: номер транзакции
            : new PaymentResult(false, null, error));                              // отказ: код ошибки
    }
}

sealed class LoggingPaymentGateway : IPaymentGateway                               // декоратор того же порта
{
    private readonly IPaymentGateway _inner;                                       // внутри — адаптер
    private readonly List<string> _log;                                            // журнал проверки
    public LoggingPaymentGateway(IPaymentGateway inner, List<string> log)          // оба приходят из контейнера
    {
        _inner = inner;                                                            // сохраняем обёрнутый порт
        _log = log;                                                                // сохраняем журнал
    }
    public Task<PaymentResult> PayAsync(PaymentRequest request, CancellationToken ct) // та же сигнатура
    {
        _log.Add($"log:{request.Amount:0.00} {request.Currency}");                 // запись до вызова — это и есть «добавить поведение»
        return _inner.PayAsync(request, ct);                                       // делегируем адаптеру
    }
}

sealed class LegacyRefundSdk                                                       // sealed: наследовать нельзя
{
    public string MakeRefund(decimal amount) => "R-77";                            // метод чужого SDK
}

sealed class LegacyRefundAdapter : IRefundService                                  // тот же приём, другой SDK
{
    private readonly LegacyRefundSdk _sdk;                                         // композиция вместо наследования
    public LegacyRefundAdapter(LegacyRefundSdk sdk) => _sdk = sdk;                 // SDK внедряется
    public string Refund(decimal amount) => _sdk.MakeRefund(amount);               // переименовали вызов
}

class LegacyReportSdk                                                              // не sealed — наследовать можно
{
    public virtual string BuildReport(int rows) => $"report({rows} rows)";         // метод, который можно переопределить
}

sealed class LegacyReportAdapter : LegacyReportSdk, IReportService                 // здесь наследование допустимо
{
    public string GetReport(int rows) => BuildReport(rows);                        // переименовали вызов
}

static class AsyncEnumerableAdapter                                                // адаптер синхронного источника в асинхронный
{
    public static async IAsyncEnumerable<string> ToAsync(                          // на входе — обычный IEnumerable
        IEnumerable<string> source,                                                // синхронный источник
        [EnumeratorCancellation] CancellationToken ct)                             // без атрибута токен не дойдёт
    {
        foreach (var item in source)                                               // перебираем источник
        {
            ct.ThrowIfCancellationRequested();                                     // проверяем отмену на каждом шаге
            await Task.Delay(50, ct);                                              // эмуляция асинхронной загрузки
            yield return item;                                                     // отдаём элемент потребителю
        }
    }
}

