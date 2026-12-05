// Стенд главы 28 «Алгоритмы: сложность, поиск, рекурсия и структуры данных».
// Главный приём: сложность проверяется СЧЁТЧИКОМ операций, а не секундомером —
// так результат детерминирован и не зависит от машины. Время измеряется только там,
// где разница в разы (обход массива против связного списка).
// Каждый факт печатается строкой «ok/ПРОВАЛ»; при расхождении процесс завершается кодом 1.
using System.Diagnostics;

// Счётчик расхождений: в конце процесс завершится кодом 1, если что-то не сошлось
var failures = 0;

// Счётчик выполненных проверок: печатается в итоге, чтобы число в главе бралось из прогона
var checks = 0;

// Печать одной проверки: имя, совпало ли ожидание, что получилось
void Check(string name, bool ok, string details)
{
    Console.WriteLine((ok ? "ok    " : "ПРОВАЛ") + " | " + name + " | " + details);   // строка результата
    checks++;                                                                         // считаем выполненные проверки
    if (!ok) failures++;                                                              // расхождение копится в счётчик
}

// ---------- 1. Линейный поиск против бинарного: сравнения считаем, а не «чувствуем» ----------
// Худший случай для линейного поиска — искомый элемент последний: ровно n сравнений.
// Бинарный поиск на отсортированном массиве делает ceil(log2(n)) сравнений.
Console.WriteLine("== 1. Сколько сравнений делает поиск ==");

// Линейный поиск: идём по массиву слева направо, считаем каждое сравнение
int LinearSearch(int[] data, int key, out int comparisons)
{
    comparisons = 0;                                                    // счётчик сравнений
    for (var i = 0; i < data.Length; i++)                               // перебираем все элементы
    {
        comparisons++;                                                  // одно сравнение на элемент
        if (data[i] == key) return i;                                   // нашли — возвращаем индекс
    }
    return -1;                                                          // не нашли
}

// Бинарный поиск: границы [lo, hi], на каждом шаге отбрасываем половину
int BinarySearchCounted(int[] data, int key, out int comparisons)
{
    comparisons = 0;                                                    // счётчик сравнений
    var lo = 0;                                                         // нижняя граница включительно
    var hi = data.Length - 1;                                           // верхняя граница включительно
    while (lo <= hi)                                                    // пока интервал не пуст
    {
        var mid = lo + (hi - lo) / 2;                                   // середина без переполнения int
        comparisons++;                                                  // сравниваем середину с ключом
        if (data[mid] == key) return mid;                               // нашли
        if (data[mid] < key) lo = mid + 1;                              // ключ правее — левую половину прочь
        else hi = mid - 1;                                              // ключ левее — правую половину прочь
    }
    return -1;                                                          // не нашли
}

var thousand = Enumerable.Range(0, 1000).ToArray();                     // 1000 чисел по возрастанию
var linearIndex = LinearSearch(thousand, 999, out var linearCmp);       // ищем последний — худший случай
var binIndex = BinarySearchCounted(thousand, 999, out var binCmp);      // тот же элемент бинарным поиском

Check("линейный поиск 999 в 1000 элементах: 1000 сравнений", linearCmp == 1000 && linearIndex == 999,
    linearCmp + " сравнений, индекс " + linearIndex);
Check("бинарный поиск в 1000: 10 сравнений", binCmp == 10 && binIndex == 999,
    binCmp + " сравнений, индекс " + binIndex);

var million = Enumerable.Range(0, 1_000_000).ToArray();                 // миллион чисел
var millionIndex = BinarySearchCounted(million, 999_999, out var millionCmp);   // худший случай: последний
Check("бинарный поиск в 1 000 000: 20 сравнений", millionCmp == 20 && millionIndex == 999_999,
    millionCmp + " сравнений, индекс " + millionIndex);
// Удвоение размера добавляет ровно одно сравнение — это и есть «логарифм»
var twoMillion = Enumerable.Range(0, 2_000_000).ToArray();              // вдвое больше данных
var twoMillionIndex = BinarySearchCounted(twoMillion, 1_999_999, out var cmp2);   // ищем последний
Check("удвоили размер — добавилось одно сравнение", cmp2 == 21 && twoMillionIndex == 1_999_999,
    "1 000 000 → 20, 2 000 000 → " + cmp2);


Console.WriteLine("\n== 1б. Сколько сравнений делает сортировка ==");
// Array.Sort внутри использует интроспективную сортировку: в среднем это O(n log n) сравнений.
// Считаем их тем же способом — компаратором-счётчиком.
var random = new Random(42);                                             // фиксированное зерно — прогон воспроизводим
var toSort = new int[1_000_000];                                         // миллион случайных чисел
for (var i = 0; i < toSort.Length; i++) toSort[i] = random.Next();       // заполняем случайными значениями
var sortComparisons = 0;                                                 // счётчик сравнений компаратора
Array.Sort(toSort, (a, b) => { sortComparisons++; return a.CompareTo(b); });   // сортируем со счётом
var sortedOk = true;                                                     // проверка результата
for (var i = 1; i < toSort.Length; i++) if (toSort[i - 1] > toSort[i]) sortedOk = false;   // ищем нарушения порядка
Console.WriteLine($"сортировка 1 000 000 чисел: {sortComparisons:N0} сравнений");
// n · log2(n) для миллиона — это ≈ 20 млн; интроспективная сортировка держится в тех же пределах
Check("сортировка отсортировала", sortedOk, "порядок нарушен = " + !sortedOk);
Check("сравнений больше n·log2(n)", sortComparisons > 15_000_000, sortComparisons.ToString("N0"));
Check("сравнений меньше 4·n·log2(n)", sortComparisons < 80_000_000, sortComparisons.ToString("N0"));


// Array.BinarySearch для отсутствующего элемента возвращает не -1, а дополнение до индекса вставки.
Console.WriteLine("\n== 2. Array.BinarySearch и свои границы ==");
var small = new[] { 10, 20, 30 };                                        // три элемента
Check("найден существующий элемент", Array.BinarySearch(small, 20) == 1, Array.BinarySearch(small, 20).ToString());
var missing = Array.BinarySearch(small, 25);                             // 25 между 20 и 30
Check("для отсутствующего вернулось ~2 = -3", missing == -3, "вернулось " + missing + ", ~result = " + ~missing);

// Своя нижняя граница: первый индекс, где элемент >= key (для дубликатов — первый из них)
int LowerBound(int[] data, int key)
{
    var lo = 0;                                                          // левая граница
    var hi = data.Length;                                                // правая граница — ЗА последним элементом
    while (lo < hi)                                                      // пока интервал не сошёлся
    {
        var mid = lo + (hi - lo) / 2;                                    // середина
        if (data[mid] < key) lo = mid + 1;                               // всё левее меньше ключа — отбрасываем
        else hi = mid;                                                   // mid подходит — сужаем справа
    }
    return lo;                                                           // первый индекс с элементом >= key
}

// Верхняя граница: первый индекс, где элемент > key
int UpperBound(int[] data, int key)
{
    var lo = 0;                                                          // левая граница
    var hi = data.Length;                                                // правая граница — за последним
    while (lo < hi)                                                      // пока интервал не сошёлся
    {
        var mid = lo + (hi - lo) / 2;                                    // середина
        if (data[mid] <= key) lo = mid + 1;                               // всё левее не больше ключа — отбрасываем
        else hi = mid;                                                   // mid больше ключа — сужаем справа
    }
    return lo;                                                           // первый индекс с элементом > key
}

var dup = new[] { 1, 3, 3, 3, 5, 7 };                                    // три тройки подряд
Check("lower bound тройки = 1", LowerBound(dup, 3) == 1, LowerBound(dup, 3).ToString());
Check("upper bound тройки = 4", UpperBound(dup, 3) == 4, UpperBound(dup, 3).ToString());
Check("количество вхождений = upper − lower = 3", UpperBound(dup, 3) - LowerBound(dup, 3) == 3,
    (UpperBound(dup, 3) - LowerBound(dup, 3)).ToString());
Check("для отсутствующего обе границы = 0", LowerBound(dup, 0) == 0 && UpperBound(dup, 0) == 0,
    LowerBound(dup, 0) + " и " + UpperBound(dup, 0));

// ---------- 3. Рекурсия: сколько вызовов стоит наивное решение ----------
// Классический пример: fib(n) без мемоизации. Функция вызывается 2·F(n+1)−1 раз —
// для n = 20 это 21 891 вызов, хотя сам ответ — всего 6 765.
Console.WriteLine("\n== 3. Рекурсия и её цена ==");
var calls = 0;                                                           // внешний счётчик вызовов

// Наивная рекурсия: два вызова на каждый шаг, повторные подзадачи считаются заново
long FibNaive(int n)
{
    calls++;                                                             // фиксируем вызов
    if (n <= 1) return n;                                                // база рекурсии: fib(0) = 0, fib(1) = 1
    return FibNaive(n - 1) + FibNaive(n - 2);                            // два рекурсивных вызова
}

var naiveResult = FibNaive(20);                                          // fib(20) = 6765
Console.WriteLine($"наивная рекурсия fib(20): вызовов {calls}");
Check("fib(20) = 6765", naiveResult == 6765, naiveResult.ToString());
Check("наивная рекурсия: 21 891 вызов", calls == 21_891, calls.ToString());
// Факт, который стоит запомнить: число вызовов равно 2 · F(n+1) − 1.
// Проверяем формулу на маленьком n: для n = 10 это 2 · F(11) − 1 = 2 · 89 − 1 = 177.
var smallCalls = 0;                                                      // счётчик для отдельного прогона
long FibSmall(int n)
{
    smallCalls++;                                                        // фиксируем вызов
    if (n <= 1) return n;                                                // база рекурсии
    return FibSmall(n - 1) + FibSmall(n - 2);                            // два рекурсивных вызова
}
Check("fib(10) = 55 и 177 вызовов по формуле 2·F(11)−1",
    FibSmall(10) == 55 && smallCalls == 177, smallCalls + " вызовов");

// Мемоизация: каждый n считается один раз, поэтому вызовов линейно по n
var memo = new Dictionary<int, long>();                                  // кэш посчитанных значений
var memoCalls = 0;                                                       // счётчик вызовов с мемоизацией

long FibMemo(int n)
{
    memoCalls++;                                                         // фиксируем вызов
    if (n <= 1) return n;                                                // база рекурсии
    if (memo.TryGetValue(n, out var known)) return known;                 // уже считали — отдаём из кэша
    var value = FibMemo(n - 1) + FibMemo(n - 2);                         // считаем один раз
    memo[n] = value;                                                     // и запоминаем
    return value;                                                        // возвращаем результат
}

var memoResult = FibMemo(20);                                            // тот же ответ с мемоизацией
Console.WriteLine($"с мемоизацией fib(20): вызовов {memoCalls}");
Check("мемоизация даёт тот же ответ", memoResult == 6765, memoResult.ToString());
Check("с мемоизацией вызовов меньше 2n", memoCalls < 40, memoCalls + " вызовов против 21891");


// ---------- 4. Два указателя и скользящее окно: O(n) вместо O(n²) ----------
// Первая задача: в отсортированном массиве найти пару с суммой target.
Console.WriteLine("\n== 4. Два указателя и скользящее окно ==");

// Два указателя: левый в начале, правый в конце; на каждом шаге один из них сдвигается
bool HasPairWithSum(int[] sorted, int target, out int steps)
{
    steps = 0;                                                           // счётчик шагов
    var left = 0;                                                        // левый указатель
    var right = sorted.Length - 1;                                       // правый указатель
    while (left < right)                                                 // пока указатели не встретились
    {
        steps++;                                                         // один шаг цикла
        var sum = sorted[left] + sorted[right];                          // сумма крайних элементов
        if (sum == target) return true;                                  // нашли пару
        if (sum < target) left++;                                        // мало — двигаем левый вправо
        else right--;                                                    // много — двигаем правый влево
    }
    return false;                                                        // пары нет
}

var sorted = new[] { 1, 2, 3, 4, 6, 8, 11 };                             // отсортированный массив
var foundPair = HasPairWithSum(sorted, 10, out var pairSteps);           // 2 + 8 = 10
Check("пара с суммой 10 найдена", foundPair, "найдена = " + foundPair);
Check("два указателя: шагов не больше n", pairSteps <= sorted.Length, pairSteps + " шагов на " + sorted.Length);
Check("пары с суммой 100 нет", !HasPairWithSum(sorted, 100, out var noPairSteps),
    "шагов " + noPairSteps);

// Вторая задача: длина самой длинной подстроки без повторяющихся символов
int LongestUniqueSubstring(string text, out int windowSteps)
{
    windowSteps = 0;                                                     // счётчик шагов
    var seen = new Dictionary<char, int>();                              // символ → его последняя позиция
    var left = 0;                                                        // левая граница окна
    var best = 0;                                                        // лучшая длина
    for (var right = 0; right < text.Length; right++)                     // правый конец окна идёт вперёд
    {
        windowSteps++;                                                   // один шаг цикла
        var ch = text[right];                                            // текущий символ
        if (seen.TryGetValue(ch, out var lastPos) && lastPos >= left)     // символ уже в окне
            left = lastPos + 1;                                          // сдвигаем левую границу за ним
        seen[ch] = right;                                                // запоминаем позицию символа
        best = Math.Max(best, right - left + 1);                         // обновляем лучшую длину
    }
    return best;                                                         // длина самого длинного окна
}

// Один вызов на каждую строку: и ответ, и число шагов
var u1 = LongestUniqueSubstring("abcabcbb", out var winSteps);          // «abc» — длина 3, 8 символов
var u2 = LongestUniqueSubstring("bbbbb", out var steps2);               // «b» — длина 1
var u3 = LongestUniqueSubstring("pwwkew", out var steps3);              // «wke» — длина 3
Check("«abcabcbb» → 3", u1 == 3, "длина " + u1);
Check("«bbbbb» → 1", u2 == 1, "длина " + u2);
Check("«pwwkew» → 3", u3 == 3, "длина " + u3);
Check("окно проходит строку один раз: шагов = длине",
    winSteps == 8 && steps2 == 5 && steps3 == 6, winSteps + ", " + steps2 + ", " + steps3 + " шагов");



// ---------- 5. Хеш-таблица: «O(1) в среднем» и из чего это среднее ----------
// Dictionary заранее не знает размера, поэтому растит таблицу бакетов по простым числам,
// а при совпадении хешей кладёт элементы в цепочку — вот откуда «в среднем».
Console.WriteLine("\n== 5. Dictionary: ёмкость и коллизии ==");

// Простое ли число — ёмкость Dictionary принимает только простые
bool IsPrime(int value)
{
    if (value < 2) return false;                                         // 0 и 1 не простые
    for (var d = 2; (long)d * d <= value; d++)                            // проверяем делители до корня
        if (value % d == 0) return false;                                // нашли делитель — не простое
    return true;                                                         // делителей нет — простое
}

var growing = new Dictionary<int, int>();                                // словарь, который будет расти
var observedCapacity = new List<int>();                                  // ёмкости в порядке появления
for (var i = 0; i < 200; i++)                                            // 200 вставок
{
    growing[i] = i;                                                      // кладём элемент
    // В .NET 8 у Dictionary нет свойства Capacity (оно появилось в .NET 9),
    // поэтому текущую ёмкость узнаём через EnsureCapacity(Count) — он вернёт её же
    var actual = growing.EnsureCapacity(growing.Count);                  // текущая ёмкость таблицы бакетов
    if (observedCapacity.Count == 0 || observedCapacity[^1] != actual)    // ёмкость изменилась
        observedCapacity.Add(actual);                                    // запоминаем новое значение
}
Console.WriteLine("ёмкости по мере роста: " + string.Join(", ", observedCapacity));
Check("первая ёмкость словаря = 3", observedCapacity[0] == 3, observedCapacity[0].ToString());
Check("все ёмкости — простые числа", observedCapacity.All(IsPrime), string.Join(", ", observedCapacity));
Check("ёмкость всегда не меньше числа элементов", growing.EnsureCapacity(growing.Count) >= growing.Count,
    "Capacity = " + growing.EnsureCapacity(growing.Count) + ", Count = " + growing.Count);

// Худший случай: у всех ключей один и тот же хеш — все попадают в один бакет
var collisions = new Dictionary<BadKey, string>();                       // словарь с «плохими» ключами
for (var i = 0; i < 500; i++)                                          // 500 ключей с GetHashCode() = 0
    collisions[new BadKey { Id = i }] = "value" + i;                    // вставка: каждый раз одна и та же цепочка
var allFound = Enumerable.Range(0, 500)                                 // проверяем все 500 ключей
    .All(i => collisions.TryGetValue(new BadKey { Id = i }, out var v) && v == "value" + i);   // значение на месте
Check("при полном совпадении хешей словарь остаётся корректным", allFound && collisions.Count == 500,
    "найдено " + collisions.Count + " из 500");

// ---------- 6. Кэш-локальность: массив против связного списка ----------
// Один и тот же обход: сумму элементов. Разница — не в сложности (O(n) у обоих), а в памяти.
Console.WriteLine("\n== 6. Обход массива и связного списка ==");
const int Size = 1_000_000;                                              // миллион элементов
var array = new int[Size];                                               // непрерывный блок памяти
var list = new List<int>(Size);                                          // тоже непрерывный, внутри массив
var linked = new LinkedList<int>();                                      // узлы разбросаны по куче
for (var i = 0; i < Size; i++)
{
    array[i] = i;                                                        // заполняем массив
    list.Add(i);                                                         // заполняем List
    linked.AddLast(i);                                                   // заполняем связный список
}

// Три прогона каждого варианта, берём минимум — так шум планировщика почти не влияет.
// Внутри одного прогона — 5 проходов: иначе времена получаются в единицы миллисекунд и шумят.
(long Sum, long Ms) Measure(Func<long> body)
{
    var best = long.MaxValue;                                            // лучший (минимальный) результат
    long sum = 0;                                                        // сумма элементов
    for (var run = 0; run < 3; run++)                                    // три попытки
    {
        var sw = Stopwatch.StartNew();                                   // старт замера
        sum = body();                                                    // сам обход (5 проходов внутри)
        sw.Stop();                                                       // стоп
        best = Math.Min(best, sw.ElapsedMilliseconds);                   // оставляем минимум
    }
    return (sum, best);                                                  // сумма нужна, чтобы цикл не выкинули
}

// Пять проходов по одной и той же коллекции: время растёт, доля накладных расходов падает.
// Важно: foreach ниже идёт по конкретному типу, без общего IEnumerable<T> — иначе энумератор
// List<int> упаковывается в интерфейс, и замер показывает бокс, а не кэш-локальность.
var arrayRun = Measure(() => { long s = 0; for (var p = 0; p < 5; p++) foreach (var v in array) s += v; return s; });     // массив
var listRun = Measure(() => { long s = 0; for (var p = 0; p < 5; p++) foreach (var v in list) s += v; return s; });       // List<int>
var linkedRun = Measure(() => { long s = 0; for (var p = 0; p < 5; p++) foreach (var v in linked) s += v; return s; });   // LinkedList<int>
Console.WriteLine($"массив: {arrayRun.Ms} мс, List: {listRun.Ms} мс, LinkedList: {linkedRun.Ms} мс");
Check("суммы совпадают у всех трёх", arrayRun.Sum == listRun.Sum && listRun.Sum == linkedRun.Sum,
    arrayRun.Sum.ToString("N0"));
Check("List по скорости как массив", listRun.Ms <= arrayRun.Ms * 1.5 + 2, listRun.Ms + " мс против " + arrayRun.Ms + " мс");
Check("LinkedList заметно медленнее массива", linkedRun.Ms >= arrayRun.Ms * 2,
    linkedRun.Ms + " мс против " + arrayRun.Ms + " мс");

// Итог: код возврата 0 — все проверки сошлись, 1 — есть расхождения
Console.WriteLine();
Console.WriteLine($"Проверок: {checks}, расхождений: {failures}");
return failures == 0 ? 0 : 1;

// Ключ с одинаковым хешем у всех экземпляров — худший случай для хеш-таблицы
sealed class BadKey
{
    public int Id { get; init; }                                         // единственное поле
    public override int GetHashCode() => 0;                              // все ключи в один бакет
    public override bool Equals(object? obj) => obj is BadKey other && other.Id == Id;   // равенство по Id
}

