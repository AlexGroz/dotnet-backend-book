-- ===== Стенд главы 26 «Кэширование»: инвалидация, когда данные меняет PL/pgSQL =====
-- Проверяется механика: процедура меняет данные и в ТОЙ ЖЕ транзакции пишет событие в outbox,
-- поэтому «сбросить ключ кэша» можно из воркера после коммита, а не из приложения.

DROP SCHEMA IF EXISTS ci CASCADE;                   -- чистая схема на каждый прогон
CREATE SCHEMA ci;                                    -- своя схема для стенда
SET search_path TO ci, public;                       -- объекты создаются в ci
SET client_min_messages TO NOTICE;                   -- показываем ok/ПРОВАЛ

CREATE OR REPLACE FUNCTION probe_check(p_name text, p_ok boolean, p_detail text DEFAULT '')
RETURNS void AS $$
BEGIN
    IF p_ok THEN
        RAISE NOTICE 'ok % %', p_name, p_detail;               -- успех
    ELSE
        RAISE EXCEPTION 'ПРОВАЛ: % %', p_name, p_detail;       -- провал роняет прогон
    END IF;
END;
$$ LANGUAGE plpgsql;

-- Тариф: единственный источник истины, который кэшируется в приложении.
CREATE TABLE tariff (
    id    int PRIMARY KEY,                          -- ключ тарифа
    price numeric(10,2) NOT NULL                    -- цена
);
INSERT INTO tariff VALUES (1, 1000.00);             -- стартовая цена

-- Outbox: события для инвалидации кэша. Пишутся в той же транзакции, что и изменение данных.
CREATE TABLE outbox (
    id      bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,   -- ключ сообщения
    channel text NOT NULL,                                     -- что сбросить (ключ кэша)
    payload jsonb NOT NULL,                                    -- данные события
    sent    boolean NOT NULL DEFAULT false                     -- обработано воркером
);

-- Ключ кэша вычисляется ОДНОЙ функцией: читатель и писатель обязаны совпасть в строке ключа.
CREATE OR REPLACE FUNCTION cache_key(p_id int) RETURNS text AS $$
    SELECT 'tariff:v3:' || p_id;                    -- версия v3 — часть ключа
$$ LANGUAGE sql IMMUTABLE;

-- Бизнес-операция: меняет тариф и в той же транзакции кладёт событие в outbox.
CREATE OR REPLACE FUNCTION update_tariff(p_id int, p_price numeric) RETURNS bigint AS $$
DECLARE
    v_outbox bigint;                                -- ключ вставленного сообщения
BEGIN
    UPDATE tariff SET price = p_price WHERE id = p_id;                 -- изменение данных
    INSERT INTO outbox (channel, payload)                              -- событие для сброса кэша
    VALUES (cache_key(p_id), jsonb_build_object('tariffId', p_id, 'price', p_price))
    RETURNING id INTO v_outbox;                                        -- запомнили ключ сообщения
    RETURN v_outbox;                                                   -- вернули его вызывающему
END;
$$ LANGUAGE plpgsql;

-- Та же операция, но с ошибкой ПОСЛЕ изменения: проверяем атомарность подтранзакции.
CREATE OR REPLACE FUNCTION update_tariff_fail(p_id int, p_price numeric) RETURNS bigint AS $$
BEGIN
    UPDATE tariff SET price = p_price WHERE id = p_id;                 -- изменение данных
    INSERT INTO outbox (channel, payload)                              -- событие в outbox
    VALUES (cache_key(p_id), jsonb_build_object('tariffId', p_id, 'price', p_price));
    RAISE EXCEPTION 'сбой после изменения';                            -- ошибка после записи
END;
$$ LANGUAGE plpgsql;

-- ---------- 1. Один вызов вне явной транзакции ----------
SELECT update_tariff(1, 1300);                      -- процедура меняет цену и пишет событие

SELECT probe_check('вызов меняет тариф и пишет outbox в одной транзакции',
    (SELECT price FROM tariff WHERE id = 1) = 1300.00                  -- цена новая
    AND (SELECT count(*) FROM outbox) = 1,                             -- ровно одно сообщение
    (SELECT 'цена ' || price || ', outbox ' || (SELECT count(*) FROM outbox) FROM tariff WHERE id = 1));

-- Ключ кэша в сообщении совпадает с тем, что считает читатель.
SELECT probe_check('ключ кэша у писателя и у читателя один',
    (SELECT channel FROM outbox ORDER BY id DESC LIMIT 1) = cache_key(1)
    AND cache_key(1) = 'tariff:v3:1',                                  -- строка ключа целиком
    (SELECT channel FROM outbox ORDER BY id DESC LIMIT 1));

-- В payload есть всё, что нужно воркеру, — без чтения таблицы тарифа.
SELECT probe_check('payload несёт id тарифа и новую цену',
    (SELECT payload ->> 'tariffId' FROM outbox ORDER BY id DESC LIMIT 1) = '1'
    AND (SELECT (payload ->> 'price')::numeric FROM outbox ORDER BY id DESC LIMIT 1) = 1300.00,
    (SELECT payload::text FROM outbox ORDER BY id DESC LIMIT 1));

-- ---------- 2. Откат транзакции ----------
BEGIN;                                              -- начало явной транзакции
SELECT update_tariff(1, 1500);                      -- меняем цену и пишем событие
ROLLBACK;                                           -- откат: не должно остаться ничего

SELECT probe_check('ROLLBACK отменяет и изменение, и сообщение в outbox',
    (SELECT price FROM tariff WHERE id = 1) = 1300.00                  -- цена вернулась
    AND (SELECT count(*) FROM outbox) = 1,                             -- сообщение не осталось
    'цена ' || (SELECT price FROM tariff WHERE id = 1) || ', outbox ' || (SELECT count(*) FROM outbox));

-- ---------- 3. Ошибка после изменения ----------
DO $$
BEGIN
    PERFORM update_tariff_fail(1, 1700);            -- функция изменит тариф, запишет событие и упадёт
EXCEPTION WHEN OTHERS THEN
    NULL;                                           -- ошибку ждём: подтранзакция откатилась целиком
END;
$$;

SELECT probe_check('ошибка в процедуре откатывает и изменение, и сообщение в outbox',
    (SELECT price FROM tariff WHERE id = 1) = 1300.00                  -- цена осталась прежней
    AND (SELECT count(*) FROM outbox) = 1,                             -- новое сообщение не осталось
    'цена ' || (SELECT price FROM tariff WHERE id = 1) || ', outbox ' || (SELECT count(*) FROM outbox));

-- ---------- 4. Воркер забирает сообщения: второй проход пустой ----------
DO $$
DECLARE
    v_first  int;                                   -- сколько сообщений забрал первый проход
    v_second int;                                   -- сколько забрал второй проход
BEGIN
    WITH c AS (                                     -- пачка неотправленных сообщений
        SELECT id FROM outbox WHERE sent = false ORDER BY id FOR UPDATE SKIP LOCKED LIMIT 10
    )
    UPDATE outbox SET sent = true FROM c WHERE outbox.id = c.id;       -- помечаем отправленными
    GET DIAGNOSTICS v_first = ROW_COUNT;                               -- сколько строк обновили

    WITH c AS (                                     -- повторный проход по тем же условиям
        SELECT id FROM outbox WHERE sent = false ORDER BY id FOR UPDATE SKIP LOCKED LIMIT 10
    )
    UPDATE outbox SET sent = true FROM c WHERE outbox.id = c.id;       -- забирать уже нечего
    GET DIAGNOSTICS v_second = ROW_COUNT;                              -- ноль

    PERFORM probe_check('воркер забирает сообщение ровно один раз',
        v_first = 1 AND v_second = 0,               -- первый проход — одно, второй — ни одного
        'первый: ' || v_first || ', второй: ' || v_second);
END;
$$;

SELECT probe_check('после обработки неотправленных сообщений не осталось',
    (SELECT count(*) FROM outbox WHERE sent = false) = 0,              -- очередь пуста
    'неотправленных: ' || (SELECT count(*) FROM outbox WHERE sent = false));

