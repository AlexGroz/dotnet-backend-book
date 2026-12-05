-- ===== Стенд главы 23 «Реляционные БД и SQL: индексы и план запроса» =====
-- Проверяется поведение PostgreSQL 16 в контейнере postgres:16, а не «так принято думать».

DROP SCHEMA IF EXISTS p CASCADE;                   -- чистая схема на каждый прогон
CREATE SCHEMA p;                                    -- своя схема, чтобы не мешать другим стендам
SET search_path TO p, public;                       -- дальше объекты создаются в p
SET client_min_messages TO NOTICE;                  -- показываем ok и ПРОВАЛ

CREATE OR REPLACE FUNCTION probe_check(p_name text, p_ok boolean, p_detail text DEFAULT '')
RETURNS void AS $$
BEGIN
    IF p_ok THEN
        RAISE NOTICE 'ok % %', p_name, p_detail;               -- успех печатаем
    ELSE
        RAISE EXCEPTION 'ПРОВАЛ: % %', p_name, p_detail;       -- провал роняет прогон
    END IF;
END;
$$ LANGUAGE plpgsql;

-- План запроса одной строкой (узлы через « / »): его можно и проверить, и напечатать.
CREATE OR REPLACE FUNCTION probe_plan(p_query text)
RETURNS text AS $$
DECLARE
    v_plan text := '';                                        -- сюда собираем план
    v_line text;                                              -- одна строка плана
BEGIN
    FOR v_line IN EXECUTE 'EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF) ' || p_query LOOP   -- разбор плана
        v_plan := v_plan || CASE WHEN v_plan = '' THEN '' ELSE ' / ' END || v_line;     -- склеиваем
    END LOOP;
    RETURN v_plan;                                            -- одна строка на выходе
END;
$$ LANGUAGE plpgsql;

-- Таблица заказов: 200 000 строк — достаточно, чтобы планировщик считал стоимости.
CREATE TABLE orders (
    id          int  PRIMARY KEY,                   -- ключ: по нему сразу есть B-tree индекс
    customer_id int  NOT NULL,                      -- чей заказ
    total       numeric(10,2) NOT NULL,             -- сумма
    created_at  date NOT NULL,                      -- дата
    status      text NOT NULL                       -- 'paid' или 'new'
);

INSERT INTO orders (id, customer_id, total, created_at, status)
SELECT g,                                          -- id = номер строки
       g % 1000,                                   -- 1000 клиентов
       (g % 10000)::numeric / 10,                  -- суммы от 0.00 до 999.90
       DATE '2024-01-01' + (g % 365),              -- даты в пределах года
       CASE WHEN g % 10 = 0 THEN 'new' ELSE 'paid' END   -- каждый десятый — новый
FROM generate_series(1, 200000) AS g;              -- 200 000 строк

ANALYZE orders;                                    -- статистика планировщику

SELECT probe_check('в таблице 200 000 строк',
                   (SELECT count(*) FROM orders) = 200000,   -- ровно столько вставили
                   '| строк: ' || (SELECT count(*) FROM orders));

-- ---------- 1. План без подходящего индекса ----------
SELECT probe_check('по неиндексированной колонке — Seq Scan',
                   probe_plan('SELECT * FROM orders WHERE total = 42.00') LIKE '%Seq Scan%',   -- читается вся таблица
                   '| ' || probe_plan('SELECT * FROM orders WHERE total = 42.00'));

SELECT probe_check('Seq Scan сообщает, сколько строк отбросил фильтр',
                   probe_plan('SELECT * FROM orders WHERE total = 42.00') LIKE '%Rows Removed by Filter:%',   -- цена «прочитать и выбросить»
                   '| ' || probe_plan('SELECT * FROM orders WHERE total = 42.00'));

SELECT probe_check('по первичному ключу — Index Scan',
                   probe_plan('SELECT * FROM orders WHERE id = 12345') LIKE '%Index Scan%',    -- поиск по B-tree
                   '| ' || probe_plan('SELECT * FROM orders WHERE id = 12345'));

-- ---------- 2. Тот же запрос после создания индекса ----------
CREATE INDEX orders_total_idx ON orders (total);   -- индекс по сумме
ANALYZE orders;                                    -- статистика после индекса

SELECT probe_check('после CREATE INDEX тот же запрос идёт по индексу',
                   probe_plan('SELECT * FROM orders WHERE total = 42.00') LIKE '%Index Scan%',  -- тот же SQL, другой план
                   '| ' || probe_plan('SELECT * FROM orders WHERE total = 42.00'));

SELECT probe_check('выборка по индексу вернула столько же строк',
                   (SELECT count(*) FROM orders WHERE total = 42.00) = 20,   -- 200000 / 10000 вариантов суммы
                   '| строк: ' || (SELECT count(*) FROM orders WHERE total = 42.00));

-- ---------- 3. Порядок колонок в составном индексе ----------
CREATE INDEX orders_customer_created_idx ON orders (customer_id, created_at);   -- (клиент, дата)
ANALYZE orders;                                                                 -- статистика

SELECT probe_check('составной индекс работает по первой колонке',
                   probe_plan('SELECT * FROM orders WHERE customer_id = 42') NOT LIKE '%Seq Scan%',
                   '| ' || probe_plan('SELECT * FROM orders WHERE customer_id = 42'));

SELECT probe_check('по второй колонке составного индекса — Seq Scan',
                   probe_plan('SELECT * FROM orders WHERE created_at = DATE ''2024-03-01''') LIKE '%Seq Scan%',   -- левый префикс не задан
                   '| ' || probe_plan('SELECT * FROM orders WHERE created_at = DATE ''2024-03-01'''));

-- ---------- 4. Функция над колонкой отключает индекс ----------
CREATE INDEX orders_created_idx ON orders (created_at);   -- отдельный индекс по дате
ANALYZE orders;                                           -- статистика

SELECT probe_check('условие по дате использует индекс',
                   probe_plan('SELECT * FROM orders WHERE created_at = DATE ''2024-03-01''') NOT LIKE '%Seq Scan%',   -- индекс есть и подходит
                   '| ' || probe_plan('SELECT * FROM orders WHERE created_at = DATE ''2024-03-01'''));

SELECT probe_check('функция над колонкой возвращает Seq Scan',
                   probe_plan('SELECT * FROM orders WHERE created_at::text LIKE ''2024-03-01%''') LIKE '%Seq Scan%',  -- индекс по created_at больше не применим
                   '| ' || probe_plan('SELECT * FROM orders WHERE created_at::text LIKE ''2024-03-01%'''));

-- ---------- 5. Сортировка и страницы ----------
SELECT probe_check('ORDER BY id LIMIT 20 не требует сортировки',
                   probe_plan('SELECT * FROM orders ORDER BY id LIMIT 20') NOT LIKE '%Sort%',   -- индекс уже отдаёт порядок
                   '| ' || probe_plan('SELECT * FROM orders ORDER BY id LIMIT 20'));

SELECT probe_check('ORDER BY по индексированной колонке тоже без Sort',
                   probe_plan('SELECT * FROM orders ORDER BY total DESC LIMIT 20') NOT LIKE '%Sort%',
                   '| ' || probe_plan('SELECT * FROM orders ORDER BY total DESC LIMIT 20'));

SELECT probe_check('LIMIT отдаёт ровно 20 строк',
                   (SELECT count(*) FROM (SELECT * FROM orders ORDER BY id LIMIT 20) s) = 20,
                   '| строк на странице: 20');

-- ---------- 6. Агрегат по всей таблице ----------
SELECT probe_check('sum(total) читает все строки: Seq Scan или Index Only Scan',
                   (probe_plan('SELECT sum(total) FROM orders') LIKE '%Seq Scan%'
                    OR probe_plan('SELECT sum(total) FROM orders') LIKE '%Index Only Scan%'),
                   '| ' || probe_plan('SELECT sum(total) FROM orders'));

-- ---------- 7. Границы: маленькая таблица ----------
CREATE TABLE tiny (id int PRIMARY KEY, v text NOT NULL);   -- таблица на 10 строк
INSERT INTO tiny SELECT g, 'x' FROM generate_series(1, 10) AS g;   -- 10 строк
CREATE INDEX tiny_v_idx ON tiny (v);                       -- индекс по v есть
ANALYZE tiny;                                              -- статистика

SELECT probe_check('на маленькой таблице планировщик обходится Seq Scan',
                   probe_plan('SELECT * FROM tiny WHERE v = ''x''') LIKE '%Seq Scan%',   -- индекс есть, но он не нужен
                   '| ' || probe_plan('SELECT * FROM tiny WHERE v = ''x'''));


