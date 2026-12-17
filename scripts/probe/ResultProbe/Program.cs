// Стенд главы «Result: ошибки как данные»: цена исключения против кода возврата,
// свой Result<T> на структуре, стек исключения, библиотека FluentResults и ProblemDetails.
// Каждая проверка печатает "ok | что проверяли | что получилось"; расхождение меняет код возврата.
using System.Diagnostics;                               // GC и Stopwatch: аллокации и время
using System.Runtime.CompilerServices;                  // [MethodImpl(NoInlining)] — кадры стека не склеиваются
using System.Runtime.ExceptionServices;                 // ExceptionDispatchInfo — перевыброс без потери стека
using FluentResults;                                    // Result, Error: библиотека Result-паттерна
using Microsoft.AspNetCore.Http;                        // Results.Problem, TypedResults.ValidationProblem
using Microsoft.Extensions.DependencyInjection;         // ServiceCollection и AddProblemDetails для фейкового контекста

var fail = 0;                                           // сколько проверок не сошлось
var total = 0;                                          // сколько проверок всего
void Check(string name, bool ok, string got)            // единый формат вывода любой проверки
{
    total++;                                            // ещё одна проверка
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} | {name} | {got}"); // печатаем результат строкой
    if (!ok) fail++;                                    // расхождение попадёт в код возврата
}

const int N = 200_000;                                  // сколько раз повторяем замеряемое действие

Console.WriteLine("== цена исключения: 200 000 операций ==");

{
    var (msThrow, bytesThrow) = Measure(() => ParseWithThrow("abc"), N); // разбор через int.Parse и catch
    var (msTry, bytesTry) = Measure(() => ParseWithTry("abc"), N);      // разбор через int.TryParse
    Check("исключение вместо ветки дороже на порядки",  // один и тот же «не число» обработан по-разному
        msThrow > msTry * 50 && bytesThrow > 0,         // ожидаем: во много раз дольше и с аллокациями
        $"{msThrow:F0} мс, {bytesThrow / 1024} КБ против {msTry:F1} мс, {bytesTry} Б");
    Check("TryParse не выделяет памяти",                // ветка возврата ничего не аллоцирует
        bytesTry == 0,                                  // ноль байт на 200 000 разборов
        $"{bytesTry} Б");                               // фактические байты
    var (_, bytesOne) = Measure(() => ParseWithThrow("abc"), 1_000); // тысяча исключений подряд
    Check("одно исключение — сотни байт",               // объект исключения и стек стоят памяти
        bytesOne / 1_000 >= 100,                        // хотя бы сто байт на исключение
        $"≈{bytesOne / 1_000} Б на одно исключение");  // среднее по тысяче
}

Console.WriteLine("\n== свой Result<T>: struct, ошибка — обычный объект ==");

{
    var readyError = new ResultError("E_STOCK", "товар кончился"); // ошибка, созданная один раз
    var (_, bytesOk) = Measure(() => Result<int>.Ok(42), N);   // успешный результат — структура
    Check("успешный Result<int> не аллоцирует",         // readonly struct живёт на стеке
        bytesOk == 0,                                   // ноль байт на 200 000 результатов
        $"{bytesOk} Б");                                // фактические байты
    var (_, bytesFail) = Measure(() => Result<int>.Fail(readyError), N); // провал с готовой ошибкой
    Check("провал с готовой ошибкой не аллоцирует",     // структура хранит ссылку, новых объектов нет
        bytesFail == 0,                                 // ноль байт на 200 000 провалов
        $"{bytesFail} Б");                              // фактические байты
    var (_, bytesChain) = Measure(() => Result<int>.Ok(21).Map(static x => x * 2).Bind(static x => Result<int>.Ok(x + 1)), N); // два шага цепочки
    Check("цепочка Map + Bind не аллоцирует",           // лямбды без захвата кэшируются компилятором
        bytesChain == 0,                                // ноль байт на 200 000 цепочек
        $"{bytesChain} Б");                             // фактические байты
    var (_, bytesNew) = Measure(() => Result<int>.Fail(new ResultError("E_STOCK", "товар кончился")), N); // новая ошибка на каждый провал
    Check("новая ошибка — это аллокация",               // Error — класс, значит объект в куче
        bytesNew / N >= 24,                             // минимум заголовок объекта и две ссылки
        $"≈{bytesNew / N} Б на ошибку");                // среднее на одну ошибку

    var failed = Result<int>.Fail(readyError);          // провал для проверки чтения Value
    var thrown = "";                                    // что вылетит при неосторожном чтении
    try { _ = failed.Value; } catch (InvalidOperationException ex) { thrown = ex.Message; } // Value у провала — исключение
    Check("Value у провала бросает InvalidOperationException", // контракт структуры: значение только у успеха
        thrown.Length > 0,                              // текст исключения не пуст
        thrown);                                        // сам текст
}

Console.WriteLine("\n== стек исключения: throw, throw ex, ExceptionDispatchInfo ==");

{
    var bad = FirstFrame(StackTraceOf(() => StackProbe.RethrowBad()));   // перевыброс через throw ex
    Check("throw ex теряет исходный кадр",              // стек начинается с места перевыброса
        bad.Contains("RethrowBad") && !bad.Contains("Thrower"), // Thrower из стека пропал
        bad);                                           // первый кадр стека
    var good = FirstFrame(StackTraceOf(() => StackProbe.RethrowGood())); // перевыброс через throw;
    Check("throw; сохраняет исходный кадр",             // стек не переписывается
        good.Contains("Thrower"),                       // первый кадр — место, где исключение родилось
        good);                                          // первый кадр стека
    var edi = FirstFrame(StackTraceOf(() => StackProbe.RethrowEdi()));   // перевыброс через ExceptionDispatchInfo
    Check("ExceptionDispatchInfo сохраняет исходный кадр", // тот же эффект в библиотечном виде
        edi.Contains("Thrower"),                        // Thrower остался в стеке
        edi);                                           // первый кадр стека
}

Console.WriteLine("\n== FluentResults 3.15.2: Result, Error, метаданные ==");

{
    var ok = Result.Ok(42);                             // успешный результат со значением
    Check("FluentResults: Ok(42)",                      // значение и признак успеха
        ok.IsSuccess && ok.Value == 42,                 // ожидаем успех со значением 42
        $"IsSuccess={ok.IsSuccess}, Value={ok.Value}"); // что получилось

    var failedFr = Result.Fail<int>("товар не найден"); // провал с одной ошибкой-строкой
    Check("FluentResults: Fail с сообщением",           // текст ошибки читается из Errors[0]
        failedFr.IsFailed && failedFr.Errors.Count == 1 && failedFr.Errors[0].Message == "товар не найден", // одна ошибка с тем же текстом
        failedFr.Errors[0].Message);                    // сам текст

    var many = Result.Fail<int>(new[] { "нет на складе", "цена не задана" }); // несколько ошибок сразу
    Check("FluentResults: несколько ошибок",            // Fail принимает список сообщений
        many.Errors.Count == 2,                         // обе ошибки на месте
        $"ошибок: {many.Errors.Count}");                // сколько пришло

    var coded = Result.Fail<int>(new FluentResults.Error("склад недоступен").WithMetadata("code", "stock_down")); // код ошибки — в метаданных
    Check("FluentResults: код ошибки в Metadata",       // метаданные — словарь «ключ → значение»
        (string?)coded.Errors[0].Metadata["code"] == "stock_down", // код на месте
        $"code={coded.Errors[0].Metadata["code"]}");    // что в метаданных

    var chainFr = Result.Ok(21).Map(x => x * 2).Bind(x => x > 0 ? Result.Ok(x + 1) : Result.Fail<int>("ноль")); // цепочка шагов
    Check("FluentResults: Map + Bind",                  // цепочка прошла до значения
        chainFr.IsSuccess && chainFr.Value == 43,       // 21 → 42 → 43
        $"Value={chainFr.Value}");                      // что получилось

    var tried = Result.Try(() => int.Parse("abc"), ex => new FluentResults.Error($"не число: {ex.Message}")); // исключение → ошибка
    Check("FluentResults: Try превращает исключение в ошибку", // блок try/catch внутри библиотеки
        tried.IsFailed && tried.Errors[0].Message.StartsWith("не число"), // ошибка с нашим текстом
        tried.Errors[0].Message);                       // сам текст

    var merged = Result.Merge(Result.Ok(), Result.Fail("вторая часть упала")); // склейка двух результатов
    Check("FluentResults: Merge собирает ошибки",       // упавшая часть делает провалом весь результат
        merged.IsFailed && merged.Errors.Count == 1,    // одна ошибка от второй части
        $"IsFailed={merged.IsFailed}, ошибок={merged.Errors.Count}"); // что получилось

    var (msFr, bytesFr) = Measure(() => Result.Ok(42), N); // FluentResults — классы, каждый Result — объект
    Check("FluentResults: каждый Ok — аллокация",       // за структуру платят временем и памятью
        bytesFr / N >= 24,                              // минимум заголовок объекта
        $"≈{bytesFr / N} Б на результат, {msFr:F1} мс на {N}"); // среднее и общее время
}

Console.WriteLine("\n== ASP.NET Core: ошибка как ProblemDetails ==");

{
    var problem = Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Товар не найден"); // готовая «проблема» HTTP
    var (status, json) = await RunHttp(problem);        // выполняем IResult в фейковом HttpContext
    Check("Results.Problem отдаёт 400 и problem+json",  // статус и тело — по RFC 9457
        status == 400 && json.Contains("\"title\":\"Товар не найден\""), // заголовок проблемы в теле
        json);                                          // тело ответа как есть

    var validation = TypedResults.ValidationProblem(new Dictionary<string, string[]> // ошибки по полям формы
    {
        ["quantity"] = new[] { "Должно быть больше 0" } // сообщение для поля quantity
    });
    var (vstatus, vjson) = await RunHttp(validation);   // тот же запуск без сервера
    Check("ValidationProblem кладёт ошибки в errors",   // ValidationProblemDetails: errors → поля
        vstatus == 400 && vjson.Contains("\"errors\"") && vjson.Contains("quantity"), // errors и поле на месте
        vjson);                                         // тело ответа как есть

    var toHttp = ToHttp(Result<int>.Fail(new ResultError("E_STOCK", "товар кончился"))); // провал своего Result → HTTP-ответ
    var (hstatus, hjson) = await RunHttp(toHttp);       // выполняем IResult в фейковом контексте
    Check("свой Result → Results.Problem",              // граница слоёв: ошибка-данные превращается в ProblemDetails
        hstatus == 400 && hjson.Contains("\"title\":\"товар кончился\""), // статус 400 и текст ошибки в title
        hjson);                                         // тело ответа как есть
}

Console.WriteLine($"\nвсего проверок: {total}, расхождений: {fail}"); // сводка по стенду
Environment.ExitCode = fail == 0 ? 0 : 1;                              // код возврата: 0 — всё сошлось

// Граница слоёв: результат-данные превращается в HTTP-ответ по RFC 9457.
static IResult ToHttp(Result<int> result) =>            // принимаем свой Result<int>
    result.IsSuccess                                    // успех?
        ? Results.Ok(result.Value)                      // да — 200 и значение
        : Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Error.Message); // нет — 400 и ProblemDetails

// Замер: время и аллокации текущего потока на times повторов одного действия.
static (double Ms, long Bytes) Measure(Action body, int times) // наносекунд не ждём: мс и байты
{
    for (var i = 0; i < 100; i++) body();               // прогрев: JIT и разовые аллокации до замера
    GC.Collect();                                       // убираем мусор перед замером
    var before = GC.GetAllocatedBytesForCurrentThread(); // сколько байт уже выделено этим потоком
    var started = Stopwatch.GetTimestamp();             // метка времени без объекта — сам Stopwatch был бы аллокацией
    for (var i = 0; i < times; i++) body();             // повторяем замеряемое действие
    var elapsed = Stopwatch.GetElapsedTime(started);    // сколько прошло с метки
    var after = GC.GetAllocatedBytesForCurrentThread(); // сколько байт стало
    return (elapsed.TotalMilliseconds, after - before); // миллисекунды и байты
}

// Разбор числа «как принято»: исключение — ветка обработки ошибки.
static bool ParseWithThrow(string text)                 // вернёт true, если разбор удался
{
    try { return int.Parse(text) >= 0; } catch (FormatException) { return false; } // FormatException и есть ветка «не число»
}

// Разбор числа без исключения: TryParse возвращает false вместо броска.
static bool ParseWithTry(string text) => int.TryParse(text, out var value) && value >= 0; // «не число» — просто false

// Запускает тело и возвращает стек перехваченного исключения строкой.
static string StackTraceOf(Action body)                 // тело обязано бросить исключение
{
    try { body(); return ""; } catch (Exception ex) { return ex.StackTrace ?? ""; } // стек — многострочный текст
}

// Первая строка стек-трейса — самый свежий кадр.
static string FirstFrame(string stack) => stack.Split('\n')[0].Trim(); // обрезаем отступы

// Выполняет IResult в DefaultHttpContext без сервера: читает статус и тело.
static async Task<(int Status, string Json)> RunHttp(IResult result) // Results.Problem умеет писать ответ сам
{
    var http = new DefaultHttpContext();                // контекст без Kestrel
    http.RequestServices = new ServiceCollection().AddLogging().AddProblemDetails().BuildServiceProvider(); // сервисы, которые просит ProblemDetails
    http.Response.Body = new MemoryStream();            // тело ответа пишем в память
    await result.ExecuteAsync(http);                    // IResult заполняет статус, заголовки и тело
    http.Response.Body.Position = 0;                    // возвращаемся к началу тела
    var json = await new StreamReader(http.Response.Body).ReadToEndAsync(); // читаем тело как строку
    return (http.Response.StatusCode, json);            // статус и JSON
}

// Свой Result<T>: значение или ошибка, без исключений в обычном потоке.
readonly struct Result<T>                               // readonly struct: живёт на стеке, аллокаций нет
{
    readonly T _value;                                  // значение при успехе
    readonly ResultError? _error;                       // ошибка при провале

    Result(T value, ResultError? error)                 // общий конструктор для Ok и Fail
    {
        _value = value;                                 // запоминаем значение
        _error = error;                                 // запоминаем ошибку
    }

    public static Result<T> Ok(T value) => new(value, null); // успех: значение есть, ошибки нет
    public static Result<T> Fail(ResultError error) => new(default!, error); // провал: ошибка есть
    public bool IsSuccess => _error is null;            // успех — это отсутствие ошибки
    public ResultError Error => _error!;                // ошибку читают только у провала

    public T Value => _error is null                    // значение читают только у успеха
        ? _value                                        // у успеха — то, что передали
        : throw new InvalidOperationException("Result — провал, значения нет"); // у провала — исключение

    public Result<TOut> Map<TOut>(Func<T, TOut> map) => // преобразование значения
        IsSuccess ? Result<TOut>.Ok(map(_value)) : Result<TOut>.Fail(Error); // успех преобразуем, провал передаём дальше

    public Result<TOut> Bind<TOut>(Func<T, Result<TOut>> bind) => // следующий шаг, который сам может упасть
        IsSuccess ? bind(_value) : Result<TOut>.Fail(Error); // успех идёт в шаг, провал передаётся дальше
}

// Ошибка как данные: код для машины и текст для человека.
sealed record ResultError(string Code, string Message); // запись: неизменяемый объект с двумя полями

// Стек исключения: как перевыброс меняет стек-трейс.
static class StackProbe
{
    [MethodImpl(MethodImplOptions.NoInlining)]          // запрет на встраивание: кадр должен остаться в стеке
    public static void Thrower() => throw new InvalidOperationException("boom"); // место рождения исключения

    [MethodImpl(MethodImplOptions.NoInlining)]          // отдельный кадр для перевыброса
    public static void RethrowBad()                     // перевыброс через throw ex
    {
#pragma warning disable CA2200                         // предупреждение отключено: показываем именно эту ошибку
        try { Thrower(); } catch (Exception ex) { throw ex; } // throw ex обнуляет стек
#pragma warning restore CA2200                         // возвращаем анализ для остального кода
    }

    [MethodImpl(MethodImplOptions.NoInlining)]          // отдельный кадр для перевыброса
    public static void RethrowGood()                    // перевыброс через throw;
    {
        try { Thrower(); } catch (Exception) { throw; } // throw; сохраняет стек
    }

    [MethodImpl(MethodImplOptions.NoInlining)]          // отдельный кадр для перевыброса
    public static void RethrowEdi()                     // перевыброс через ExceptionDispatchInfo
    {
        try { Thrower(); } catch (Exception ex) { ExceptionDispatchInfo.Capture(ex).Throw(); } // библиотечный перевыброс
    }
}
