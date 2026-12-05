# Стенды для проверки утверждений книги

Каждый стенд сам сверяет факты с ожидаемыми значениями и возвращает код 1, если что-то
разошлось. То есть это ещё и регрессионные тесты для текста глав: если после обновления
пакета поведение изменилось — стенд об этом скажет.

Всё запускается из корня репозитория и не требует свободных портов (порт выбирает ОС),
фоновых серверов и ручных `curl`.

## JWT: поля заголовка и параметры проверки

```bash
dotnet run --project scripts/probe/JwtProbe
```

Поднимает минимальный API в своём же процессе и прогоняет набор токенов через четыре
конфигурации `JwtBearer`:

| схема | конфигурация | что показывает |
|---|---|---|
| A | `IssuerSigningKeys = [k1]` | один ключ: `kid` в токене не нужен |
| B | `IssuerSigningKeys = [k1, k2]` | два ключа: ключ выбирается по `kid` |
| C | `k1` + `ValidTypes = ["at+jwt"]` | проверка `typ` по RFC 9068 |
| D | `k1` + `RequireSignedTokens = false` | почему `alg=none` отклоняется по умолчанию |

Покрывает: `typ` (`JWT` / `at+jwt` / отсутствует), `kid` (совпал / чужой / неизвестный,
один и два ключа), `alg=none`. Ожидаемые коды — те же, что в таблицах главы 35.

## Авторизация: требования, обработчики, ресурс

```bash
dotnet run --project scripts/probe/AuthzProbe
```

Три блока проверок:

1. **Метаданные** — у `IAuthorizationRequirement` ноль членов; `RequireAuthenticatedUser()`
   даёт `DenyAnonymousAuthorizationRequirement` без полей и свойств;
   `OperationAuthorizationRequirement` — пример требования с данными (одно свойство `Name`).
2. **Поведение без HTTP** — `IAuthorizationService.AuthorizeAsync`: вызов обработчика на
   каждый экземпляр требования, «выполнены все требования», `Succeed` только со «своим»
   экземпляром, параметризованное требование (порог 1000 против 100).
3. **`RequireAuthorization` на эндпоинте** — в `context.Resource` приходит
   `DefaultHttpContext`, поэтому обработчик с ресурсом `Order` не вызывается и запрос
   получает 403.

## HTTP и Kestrel: что делает веб-сервер сам

```bash
dotnet run --project scripts/probe/KestrelProbe
```

Поднимает два настоящих Kestrel в своём же процессе (обычный порт и отдельный h2c-порт) и говорит
с ними **сырыми байтами по TCP** — без `HttpClient` и без `curl`:

1. **Значения по умолчанию** — `KestrelServerLimits`, `KestrelServerOptions`,
   `SocketTransportOptions`: строка запроса, заголовки, тело, таймауты, лимиты HTTP/2.
2. **HTTP/1.1** — заголовки ответа как есть (`Server: Kestrel`, `Date`), два запроса в одном
   соединении (keep-alive), `HTTP/1.0` → `Connection: close`, запрос без `Host` → 400,
   ответ без `Content-Length` → `Transfer-Encoding: chunked`, синхронная запись при
   `AllowSynchronousIO = false` бросает исключение.
3. **Отказы сервера** — 414 (длинный URI), 431 (большие и многочисленные заголовки), 413
   (большое тело), 408 (медленные заголовки), закрытие соединения после `KeepAliveTimeout`.
4. **HTTP/2 без TLS** — `Http1AndHttp2` отвечает кадром GOAWAY, явный `HttpProtocols.Http2` —
   кадром SETTINGS.
5. **HTTP/3 без TLS** — Kestrel не стартует: `HTTP/3 requires HTTPS.`

Ожидаемые коды и байты — те же, что в таблицах главы 18.

## Модель памяти: что реально проверяется прогоном

```bash
dotnet run --project scripts/probe/MemoryModelProbe
```

Один процесс, 8 потоков по 200 000 инкрементов (ожидаемый итог — 1 600 000):

1. **Обычный `counter++`** — печатает, сколько обновлений потерялось (число от запуска к запуску разное).
2. **`Interlocked.Increment`** — итог обязан быть точным, иначе `ПРОВАЛ`.
3. **`lock` вокруг `++`** — тот же точный итог.
4. **CAS-цикл на `Interlocked.CompareExchange`** — максимум из 400 000 попыток совпадает с ожидаемым.
5. **`Interlocked.Exchange`** — «одноразовый захват» достаётся ровно одному потоку.
6. **Наблюдение (не проверка):** цикл ожидания по обычному полю и по `volatile`-полю. Результат помечен
   `info`: документация прямо называет поведение без `volatile` недетерминированным, поэтому в главе
   требования к порядку даны цитатами, а не прогоном.

## SOLID и DDD: что проверяется прогоном

```bash
dotnet run --project scripts/probe/SolidProbe
dotnet run --project scripts/probe/DddProbe
```

`SolidProbe` (13 проверок, глава 10 раздела «Паттерны»):

1. Запись `int` в `string[]`, выданный как `object[]` — `ArrayTypeMismatchException` и его дословный текст.
2. `ReadOnlyCollection<int>`: `Add` через `IList<T>` бросает `NotSupportedException`, чтение работает.
3. Состав интерфейсов: у `IList<T>` 13 имён вместе с унаследованными, у `IReadOnlyList<T>` — 3; отдельной
   строкой — ловушка `GetMethods()` (базовые интерфейсы не видны).
4. `Stream.CanRead`/`CanWrite` у `MemoryStream` и у `Console.OpenStandardOutput()`.
5. Квадрат, выданный за прямоугольник: площадь 16 вместо 20.
6. Подмена реализации за интерфейсом: тип параметра конструктора — интерфейс, суммы 1000 и 800.

`DddProbe` (19 проверок, глава 11):

1. `record` против класса: равенство по значениям, `ReferenceEquals` = False, хеши совпадают.
2. Правила внутри value object: разные валюты и отрицательная сумма отвергаются.
3. Инварианты агрегата: лимит позиций и количество > 0; после отказа состояние не меняется.
4. Повторная оплата отвергается на уровне домена.
5. `Lines` объявлен как `IReadOnlyCollection<OrderLine>`, внутри — `List<OrderLine>`.
6. События копятся в агрегате и забираются один раз (`PullEvents`).
7. Приведение `IReadOnlyCollection` к `IList` проходит — тип в подписи не защищает инвариант.

## Подсветка C#-блоков

```bash
node scripts/hljs-check.js                 # все главы
node scripts/hljs-check.js ch36-authorization.html
```

highlight.js отдаёт список параметров одним `span.hljs-params` и внутри не разбирает:
`//`-комментарий там не окрашивается, а `)` из комментария ломает блок. Скрипт находит
такие блоки (highlight.js скачивается один раз в `scripts/.cache/`).

## Точные цитаты из RFC

```bash
python3 scripts/rfc_quote.py 7519 5.1      # «typ» в RFC 7519
python3 scripts/rfc_quote.py 7515 4.1.4    # «kid» в RFC 7515
python3 scripts/rfc_quote.py 9068 2.1      # заголовок access token (at+jwt)
```

Печатает нужный раздел из `.txt`-версии RFC (скачивается в `scripts/.cache/`), чтобы
цитировать дословно, а не по памяти и не вытаскивая текст из HTML.
