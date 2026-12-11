// Сага в миниатюре: что остаётся от «всё или ничего», когда общей транзакции нет.
// Стенд главы 38: нет изоляции, семантическая блокировка, типы шагов и две гонки компенсаций.
using Microsoft.Data.Sqlite;                                          // SQLite: нужны настоящие транзакции и уникальные индексы

const string cs = "Data Source=data/saga.db";                         // файл, а не :memory: — состояние должно пережить «рестарт»
Directory.CreateDirectory("data");                                    // каталог для файла базы

var log = new List<string>();                                         // журнал событий саги по порядку
var fails = 0;                                                        // число расхождений
var total = 0;                                                        // число выполненных проверок

void Check(string name, bool ok, string got)                          // печать одной проверки
{
    total++;                                                          // ещё одна проверка
    Console.WriteLine((ok ? "ok     | " : "ПРОВАЛ | ") + name + " | " + got); // результат в одну строку
    if (!ok) fails++;                                                 // расхождение — в счётчик
}

SqliteConnection Open()                                               // новое соединение = «ещё один процесс»
{
    var c = new SqliteConnection(cs);                                 // соединение с файлом базы
    c.Open();                                                         // открываем сразу
    return c;                                                         // отдаём вызывающему
}

int Exec(SqliteConnection c, string sql, params (string, object?)[] ps) // выполнить команду, вернуть число строк
{
    using var cmd = c.CreateCommand();                                // команда на этом соединении
    cmd.CommandText = sql;                                            // текст SQL
    foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value); // параметры, без склейки строк
    return cmd.ExecuteNonQuery();                                     // сколько строк изменено
}

string Scalar(SqliteConnection c, string sql, params (string, object?)[] ps) // одно значение из запроса
{
    using var cmd = c.CreateCommand();                                // команда
    cmd.CommandText = sql;                                            // текст SQL
    foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value); // параметры
    return cmd.ExecuteScalar()?.ToString() ?? "";                     // NULL → пустая строка
}

string St(SqliteConnection c, string sagaId) =>                       // состояние саги из базы
    Scalar(c, "SELECT State FROM saga WHERE Id=@s", ("@s", sagaId));  // единственное поле — строка состояния

bool Pivot(SqliteConnection c, string sagaId) =>                      // пройдена ли точка невозврата
    Scalar(c, "SELECT PivotDone FROM saga WHERE Id=@s", ("@s", sagaId)) == "1"; // 1 → откат запрещён

decimal Balance(SqliteConnection c, string sagaId) =>                 // сколько денег «в пути» по этой саге
    decimal.Parse(Scalar(c, "SELECT COALESCE(SUM(Amount),0) FROM ledger WHERE SagaId=@s", ("@s", sagaId))); // сумма проводок

bool Charge(SqliteConnection c, string sagaId)                        // шаг «списать деньги»: проводка в журнал
{
    Exec(c, "INSERT INTO ledger(SagaId, Kind, Amount) VALUES(@s,'charge',-100)", ("@s", sagaId)); // −100 на счёте
    return true;                                                      // шаг удался
}

void NewSaga(string id, string orderId)                               // создать сагу и её заказ
{
    using var c = Open();                                             // соединение
    Exec(c, "INSERT INTO saga(Id, State, PivotDone) VALUES(@s,'RUNNING',0)", ("@s", id)); // сага в работе
    Exec(c, "INSERT INTO orders(Id, Status) VALUES(@o,'NEW')", ("@o", orderId)); // заказ в начальном статусе
}

// Шаг саги: эффект + отметка в базе. Возвращает false, если эффект не удался.
bool DoStep(string sagaId, string step, bool pivot, Func<SqliteConnection, bool> body)
{
    using var c = Open();                                             // своё соединение на шаг
    var already = Scalar(c, "SELECT COUNT(*) FROM steps WHERE SagaId=@s AND Step=@st AND Done=1",
        ("@s", sagaId), ("@st", step));                               // шаг уже выполнен (например, до рестарта)?
    if (already == "1")                                               // повторный вызов не должен повторять эффект
    {
        log.Add("skip:" + step);                                      // журнал: шаг пропущен
        return true;                                                  // считаем выполненным
    }
    log.Add("do:" + step);                                            // журнал: шаг начался
    if (!body(c))                                                     // эффект шага не удался
    {
        log.Add("fail:" + step);                                      // журнал: сбой шага
        return false;                                                 // отменять нечего: локальная транзакция не прошла
    }
    Exec(c, "INSERT OR REPLACE INTO steps(SagaId, Step, Done) VALUES(@s,@st,1)",
        ("@s", sagaId), ("@st", step));                               // отметка «выполнен»
    if (pivot) Exec(c, "UPDATE saga SET PivotDone=1 WHERE Id=@s", ("@s", sagaId)); // поворотная транзакция: дальше только вперёд
    var pending = Exec(c, "DELETE FROM pending_undo WHERE SagaId=@s AND Step=@st",
        ("@s", sagaId), ("@st", step));                               // была ли отмена, пришедшая раньше события
    if (pending == 1)                                                 // отмена ждала именно этого шага
    {
        Exec(c, "INSERT OR IGNORE INTO applied_undo(SagaId, Step) VALUES(@s,@st)",
            ("@s", sagaId), ("@st", step));                           // занимаем квитанцию отмены
        Exec(c, "INSERT INTO ledger(SagaId, Kind, Amount) VALUES(@s,'refund',100)", ("@s", sagaId)); // эффект отмены
        log.Add("undo:" + step + "(deferred)");                       // журнал: отмена применена сразу после шага
    }
    return true;                                                      // шаг выполнен
}

// Компенсация: ровно один эффект на шаг, и только если шаг вообще был.
string UndoStep(string sagaId, string step)
{
    using var c = Open();                                             // своё соединение на отмену
    if (Pivot(c, sagaId))                                             // точка невозврата пройдена
        return "refused:после pivot";                                 // откат запрещён — только повтор вперёд
    var done = Scalar(c, "SELECT COUNT(*) FROM steps WHERE SagaId=@s AND Step=@st AND Done=1",
        ("@s", sagaId), ("@st", step));                               // шаг выполнялся?
    if (done != "1")                                                  // события ещё не было
    {
        Exec(c, "INSERT OR IGNORE INTO pending_undo(SagaId, Step) VALUES(@s,@st)",
            ("@s", sagaId), ("@st", step));                           // отмену откладываем
        log.Add("undo:" + step + "(pending)");                        // журнал: отмена отложена
        return "deferred";                                            // применим, когда шаг выполнится
    }
    var first = Exec(c, "INSERT OR IGNORE INTO applied_undo(SagaId, Step) VALUES(@s,@st)",
        ("@s", sagaId), ("@st", step));                               // квитанция отмены: уникальный индекс решает гонку
    if (first == 0) return "already";                                 // отмена уже применена — второй раз ничего не делаем
    Exec(c, "INSERT INTO ledger(SagaId, Kind, Amount) VALUES(@s,'refund',100)", ("@s", sagaId)); // сам эффект отмены
    log.Add("undo:" + step);                                          // журнал: отмена выполнена
    return "applied";                                                 // применено
}

// Схема стенда: заказы, сама сага, шаги, квитанции отмен, отложенные отмены, деньги, ручной разбор.
using (var c = Open())                                                // соединение для схемы
{
    Exec(c, """
        CREATE TABLE orders (Id TEXT PRIMARY KEY, Status TEXT NOT NULL);
        CREATE TABLE saga (Id TEXT PRIMARY KEY, State TEXT NOT NULL, PivotDone INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE steps (SagaId TEXT NOT NULL, Step TEXT NOT NULL, Done INTEGER NOT NULL,
                            PRIMARY KEY (SagaId, Step));
        CREATE TABLE applied_undo (SagaId TEXT NOT NULL, Step TEXT NOT NULL, PRIMARY KEY (SagaId, Step));
        CREATE TABLE pending_undo (SagaId TEXT NOT NULL, Step TEXT NOT NULL, PRIMARY KEY (SagaId, Step));
        CREATE TABLE ledger (Id INTEGER PRIMARY KEY AUTOINCREMENT, SagaId TEXT NOT NULL,
                             Kind TEXT NOT NULL, Amount REAL NOT NULL);
        CREATE TABLE manual (SagaId TEXT NOT NULL, Step TEXT NOT NULL, Reason TEXT NOT NULL);
        """);                                                         // семь таблиц: всё состояние саги лежит в базе
}

// ── Сценарий 1: изоляции нет, а семантическая блокировка есть ─────────────────────────
NewSaga("s1", "o1");                                                  // сага s1 и её заказ o1
using (var c = Open())                                                // «писатель» — тот же процесс саги
{
    var locked = Exec(c, "UPDATE orders SET Status='CHARGING' WHERE Id='o1' AND Status='NEW'"); // заняли заказ под шаг оплаты
    using var other = Open();                                         // «читатель» — другой клиент, другое соединение
    var seen = Scalar(other, "SELECT Status FROM orders WHERE Id='o1'"); // что он видит прямо сейчас
    Check("промежуточный статус виден снаружи (изоляции нет)",
          locked == 1 && seen == "CHARGING", "статус снаружи: " + seen); // сага ещё не закончилась, а состояние уже видно
    var second = Exec(c, "UPDATE orders SET Status='RESERVING' WHERE Id='o1' AND Status='NEW'"); // второй писатель: тот же переход
    Check("семантическая блокировка отсекает второго писателя",
          second == 0, "строк изменено: " + second);                  // 0 строк: статус уже не NEW
}

// ── Сценарий 2: сбой компенсируемого шага — откат назад по цепочке ─────────────────────
log.Clear();                                                          // чистый журнал
NewSaga("s2", "o2");                                                  // сага s2 и заказ o2
DoStep("s2", "charge", false, c => Charge(c, "s2"));                   // деньги списаны
DoStep("s2", "reserve", false, _ => false);                           // резерв не удался
UndoStep("s2", "charge");                                             // отменяем то, что успело выполниться
Check("откат идёт от последнего выполненного шага назад",
      string.Join(", ", log) == "do:charge, do:reserve, fail:reserve, undo:charge", string.Join(", ", log));

// ── Сценарий 3: поворотная транзакция и повторяемый шаг ────────────────────────────────
log.Clear();                                                          // чистый журнал
NewSaga("s3", "o3");                                                  // сага s3
DoStep("s3", "charge", false, c => Charge(c, "s3"));                   // компенсируемый шаг
DoStep("s3", "reserve", true, _ => true);                             // ПОВОРОТНАЯ транзакция: точка невозврата
var refusal = UndoStep("s3", "charge");                               // пробуем откатить шаг до pivot
Check("после pivot компенсация запрещена", refusal == "refused:после pivot", refusal);

var tries = 0;                                                        // попытки повторяемого шага
var shipped = false;                                                  // получилось?
while (!shipped && tries < 3)                                         // повторяемый шаг повторяют вперёд, а не откатывают
{
    tries++;                                                          // очередная попытка
    log.Add("retry:ship");                                            // журнал попытки
    shipped = DoStep("s3", "ship", false, _ => tries == 3);            // с третьей попытки получается
}
Check("повторяемый шаг повторяется до успеха", shipped && tries == 3, "попыток: " + tries);

// ── Сценарий 4: компенсация пришла дважды ──────────────────────────────────────────────
var again = UndoStep("s2", "charge");                                 // та же отмена второй раз
using (var c = Open())                                                // проверяем эффект по деньгам
{
    var refunds = Scalar(c, "SELECT COUNT(*) FROM ledger WHERE SagaId='s2' AND Kind='refund'"); // сколько возвратов записано
    Check("двойная компенсация даёт один эффект",
          again == "already" && refunds == "1" && Balance(c, "s2") == 0, "возвратов: " + refunds);
}

// ── Сценарий 5: отмена пришла раньше самого события ────────────────────────────────────
log.Clear();                                                          // чистый журнал
NewSaga("s5", "o5");                                                  // сага s5
var early = UndoStep("s5", "charge");                                 // отмена раньше шага
DoStep("s5", "charge", false, c => Charge(c, "s5"));                   // теперь пришёл и сам шаг
var late = UndoStep("s5", "charge");                                  // и ещё одна отмена — уже после
using (var c = Open())                                                // итог по деньгам и квитанциям
{
    var applied = Scalar(c, "SELECT COUNT(*) FROM applied_undo WHERE SagaId='s5'"); // применённых отмен
    Check("отмена раньше события откладывается и применяется один раз",
          early == "deferred" && late == "already" && applied == "1" && Balance(c, "s5") == 0,
          $"{early} → {late}, отмен: {applied}");
}

// ── Сценарий 6: компенсация не удалась — это ручной разбор, а не «повторим ещё» ────────
NewSaga("s6", "o6");                                                  // сага s6
DoStep("s6", "charge", false, c => Charge(c, "s6"));                   // деньги списаны
using (var c = Open())                                                // компенсация упала
{
    Exec(c, "UPDATE saga SET State='COMPENSATION_FAILED' WHERE Id='s6'"); // состояние саги: деньги списаны, откат не прошёл
    Exec(c, "INSERT INTO manual(SagaId, Step, Reason) VALUES('s6','charge','refund timeout')"); // задача в ручной разбор
}
using (var c = Open())                                                // новое соединение — как новый процесс
{
    var manual = Scalar(c, "SELECT COUNT(*) FROM manual WHERE SagaId='s6'"); // сколько задач на разбор
    Check("упавшая компенсация остаётся видимой и уходит в ручной разбор",
          St(c, "s6") == "COMPENSATION_FAILED" && manual == "1", St(c, "s6") + ", задач: " + manual);
}

// ── Сценарий 7: состояние переживает рестарт ───────────────────────────────────────────
log.Clear();                                                          // чистый журнал
var resumed = DoStep("s3", "charge", false,                              // «новый процесс» повторяет уже сделанный шаг
    _ => throw new Exception("эффект не должен повториться"));           // тело не должно выполниться вообще
Check("после рестарта выполненный шаг не повторяется",
      resumed && string.Join(", ", log) == "skip:charge", string.Join(", ", log));

Console.WriteLine($"\nПроверок: {total}, расхождений: {fails}");        // итог прогона
return fails == 0 ? 0 : 1;                                            // код возврата: 1 при расхождении



