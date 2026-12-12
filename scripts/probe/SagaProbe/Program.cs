// Сага: последовательность локальных действий, у каждого есть компенсация.
// Стенд проверяет три утверждения о порядке откатов — то, что чаще всего
// путают на интервью: «что именно откатывается и в каком порядке».

var log = new List<string>();                                   // журнал: что произошло, по порядку

// Шаг саги: имя, прямое действие и обратное к нему.
static Step Make(List<string> log, string name, bool fail = false) => new(
    name,                                                       // имя шага
    () =>                                                       // прямое действие
    {
        log.Add("do:" + name);                                  // фиксируем выполнение
        return fail                                             // этот шаг имитирует сбой
            ? Task.FromException(new InvalidOperationException(name))
            : Task.CompletedTask;
    },
    () =>                                                       // компенсация
    {
        log.Add("undo:" + name);                                // фиксируем откат
        return Task.CompletedTask;
    });

// Прогон саги: шаги по порядку, при сбое — откат уже выполненных в обратном порядке.
static async Task<Exception?> RunAsync(List<string> log, Step[] steps)
{
    var done = new List<Step>();                                // успешно пройденные шаги — откатываем только их
    foreach (var step in steps)                                 // идём вперёд по цепочке
    {
        try
        {
            await step.Do();                                    // локальная транзакция шага
            done.Add(step);                                     // запоминаем: этот шаг можно откатить
        }
        catch (Exception ex)                                    // шаг упал
        {
            for (var i = done.Count - 1; i >= 0; i--)            // откат: с последнего выполненного назад
                await done[i].Undo();                           // компенсация шага
            return ex;                                          // чем закончилось
        }
    }
    return null;                                                // все шаги прошли, откатов нет
}

var fails = 0;                                                  // счётчик расхождений
var total = 0;                                                  // счётчик выполненных проверок
void Check(string name, bool ok, string got)                    // печать одной проверки
{
    total++;                                                    // ещё одна проверка
    Console.WriteLine((ok ? "ok     | " : "ПРОВАЛ | ") + name + " | " + got);
    if (!ok) fails++;
}

// Сценарий 1: сбой на третьем шаге (резерв товара) — деньги уже списаны.
log.Clear();                                                    // чистый журнал
var err = await RunAsync(log, new[]
{
    Make(log, "order"),                                         // 1) создать заказ
    Make(log, "charge"),                                        // 2) списать деньги
    Make(log, "reserve", fail: true),                           // 3) зарезервировать товар — упадёт
    Make(log, "ship"),                                          // 4) отгрузить (не дойдёт)
});
var trace = string.Join(", ", log);                             // одной строкой для наглядности

Check("сбой на третьем шаге поймали", err is InvalidOperationException, err?.GetType().Name ?? "нет");
Check("компенсации идут в обратном порядке",
      trace == "do:order, do:charge, do:reserve, undo:charge, undo:order", trace);
Check("упавший шаг не компенсируется",
      !log.Contains("undo:reserve"), "undo:reserve в журнале: " + log.Contains("undo:reserve"));
Check("шаг после сбоя не выполнялся",
      !log.Contains("do:ship"), "do:ship в журнале: " + log.Contains("do:ship"));

// Сценарий 2: всё прошло — компенсаций быть не должно.
log.Clear();                                                    // чистый журнал
var ok2 = await RunAsync(log, new[]
{
    Make(log, "order"),                                         // 1) создать заказ
    Make(log, "charge"),                                        // 2) списать деньги
    Make(log, "reserve"),                                       // 3) зарезервировать товар
    Make(log, "ship"),                                          // 4) отгрузить
});
Check("успешная сага не делает откатов",
      ok2 is null && log.Count == 4 && log.TrueForAll(x => x.StartsWith("do:")), string.Join(", ", log));

Console.WriteLine($"\nПроверок: {total}, расхождений: {fails}");
return fails == 0 ? 0 : 1;                                      // код возврата: 1 при расхождении

// Шаг саги: имя, прямое действие, компенсация.
internal sealed record Step(string Name, Func<Task> Do, Func<Task> Undo);
