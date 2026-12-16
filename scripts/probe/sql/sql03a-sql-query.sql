-- ===== Стенд главы 3a «SQL: выборка данных — WHERE, ORDER BY, JOIN, GROUP BY, DISTINCT» =====
-- Проверяется поведение PostgreSQL 16, а не «так принято думать».

DROP SCHEMA IF EXISTS b CASCADE;                   -- чистая схема на каждый прогон
CREATE SCHEMA b;                                    -- своя схема для стенда
SET search_path TO b, public;                       -- объекты создаются в b
SET client_min_messages TO NOTICE;                  -- показываем ok/ПРОВАЛ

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
CREATE TABLE customer (
    id   int  PRIMARY KEY,                         -- ключ клиента
    name text NOT NULL,                            -- имя
    city text                                      -- город может быть неизвестен (NULL)
);
INSERT INTO customer VALUES
    (1, 'Анна',  'Москва'),                        -- два клиента из Москвы
    (2, 'Борис', 'Москва'),                        -- это нужно для self join ниже
    (3, 'Вера',  NULL);                            -- город неизвестен

CREATE TABLE orders (
    id          int  PRIMARY KEY,                  -- ключ заказа
    customer_id int  NOT NULL REFERENCES customer(id),   -- чей заказ
    total       numeric(10,2) NOT NULL,            -- сумма
    created_at  date NOT NULL,                     -- дата
    status      text NOT NULL                      -- 'paid' или 'new'
);
INSERT INTO orders VALUES
    (10, 1, 5000.00, '2024-01-10', 'paid'),        -- заказ Анны
    (11, 1, 1500.00, '2024-02-11', 'paid'),        -- второй заказ Анны
    (12, 2,  300.00, '2024-03-12', 'new');         -- заказ Бориса

-- ---------- 1. SELECT, WHERE, ORDER BY ----------
SELECT probe_check('WHERE сравнивает по значению',
                   (SELECT count(*) FROM orders WHERE total BETWEEN 1000 AND 6000) = 2,   -- 5000 и 1500
                   'строк: ' || (SELECT count(*) FROM orders WHERE total BETWEEN 1000 AND 6000));

SELECT probe_check('LIKE чувствителен к регистру, ILIKE — нет',
                   (SELECT count(*) FROM customer WHERE name LIKE 'А%') = 1          -- 'Анна'
                   AND (SELECT count(*) FROM customer WHERE name ILIKE 'а%') = 1,    -- тоже 'Анна'
                   'LIKE: ' || (SELECT count(*) FROM customer WHERE name LIKE 'А%')
                   || ', ILIKE: ' || (SELECT count(*) FROM customer WHERE name ILIKE 'а%'));

-- По умолчанию ASC ставит NULL последними, DESC — первыми.
SELECT probe_check('ASC: NULL в конце',
                   (SELECT city FROM customer ORDER BY city ASC LIMIT 1 OFFSET 2) IS NULL,   -- третья строка
                   'третья строка: ' || coalesce((SELECT city FROM customer ORDER BY city ASC LIMIT 1 OFFSET 2), 'NULL'));

SELECT probe_check('DESC: NULL в начале',
                   (SELECT city FROM customer ORDER BY city DESC LIMIT 1) IS NULL,           -- первая строка
                   'первая строка: ' || coalesce((SELECT city FROM customer ORDER BY city DESC LIMIT 1), 'NULL'));

SELECT probe_check('ORDER BY ... NULLS LAST переопределяет умолчание',
                   coalesce((SELECT city FROM customer ORDER BY city DESC NULLS LAST LIMIT 1), 'NULL') IS NOT NULL,   -- город есть
                   'первая строка: ' || coalesce((SELECT city FROM customer ORDER BY city DESC NULLS LAST LIMIT 1), 'NULL'));

SELECT probe_check('ORDER BY понимает алиас и номер колонки',
                   (SELECT total FROM orders ORDER BY 1 DESC LIMIT 1) = 5000,       -- первая колонка = total
                   'максимум: ' || (SELECT total FROM orders ORDER BY 1 DESC LIMIT 1));

SELECT probe_check('LIMIT считает строки уже после WHERE и ORDER BY',
                   (SELECT id FROM orders WHERE status = 'paid' ORDER BY total DESC LIMIT 1) = 10,   -- самый дорогой оплаченный
                   'id: ' || (SELECT id FROM orders WHERE status = 'paid' ORDER BY total DESC LIMIT 1));

-- Порядок выполнения: WHERE считается ДО SELECT, поэтому алиаса из SELECT там ещё нет.
DO $$
BEGIN
    BEGIN
        PERFORM (SELECT total * 2 AS doubled FROM orders WHERE doubled > 100);   -- алиаса в WHERE не существует
        PERFORM probe_check('алиас из SELECT не виден в WHERE', false, 'запрос прошёл');
    EXCEPTION WHEN undefined_column THEN
        PERFORM probe_check('алиас из SELECT не виден в WHERE', true, 'undefined_column: WHERE выполняется до SELECT');
    END;
END $$;

SELECT probe_check('зато в ORDER BY алиас виден',
                   (SELECT total * 2 AS doubled FROM orders ORDER BY doubled DESC LIMIT 1) = 10000,   -- 2 × 5000
                   'максимум doubled: ' || (SELECT total * 2 AS doubled FROM orders ORDER BY doubled DESC LIMIT 1));

-- ---------- 2. Соединения ----------
SELECT probe_check('INNER JOIN оставляет только совпадения',
                   (SELECT count(*) FROM customer c JOIN orders o ON o.customer_id = c.id) = 3,   -- 2 заказа Анны + 1 Бориса
                   'строк: ' || (SELECT count(*) FROM customer c JOIN orders o ON o.customer_id = c.id));

SELECT probe_check('LEFT JOIN сохраняет клиента без заказов',
                   (SELECT count(*) FROM customer c LEFT JOIN orders o ON o.customer_id = c.id) = 4,   -- 3 + строка Веры
                   'строк: ' || (SELECT count(*) FROM customer c LEFT JOIN orders o ON o.customer_id = c.id));

SELECT probe_check('count(*) и count(o.id) на LEFT JOIN дают разное',
                   (SELECT count(o.id) FROM customer c LEFT JOIN orders o ON o.customer_id = c.id) = 3,   -- NULL не считается
                   'count(*) = 4, count(o.id) = ' || (SELECT count(o.id) FROM customer c LEFT JOIN orders o ON o.customer_id = c.id));

-- Классическая ловушка: условие по правой таблице в WHERE превращает LEFT в INNER.
SELECT probe_check('условие в WHERE убивает LEFT JOIN',
                   (SELECT count(*) FROM customer c LEFT JOIN orders o ON o.customer_id = c.id
                     WHERE o.status = 'paid') = 2,                    -- остались только оплаченные
                   'строк: ' || (SELECT count(*) FROM customer c LEFT JOIN orders o ON o.customer_id = c.id
                     WHERE o.status = 'paid'));

SELECT probe_check('условие в ON сохраняет LEFT JOIN',
                   (SELECT count(*) FROM customer c LEFT JOIN orders o
                      ON o.customer_id = c.id AND o.status = 'paid') = 4,   -- строка Веры осталась
                   'строк: ' || (SELECT count(*) FROM customer c LEFT JOIN orders o
                      ON o.customer_id = c.id AND o.status = 'paid'));

SELECT probe_check('FULL JOIN даёт обе стороны',
                   (SELECT count(*) FROM customer c FULL JOIN orders o ON o.customer_id = c.id) = 4,   -- 3 совпадения + Вера
                   'строк: ' || (SELECT count(*) FROM customer c FULL JOIN orders o ON o.customer_id = c.id));

SELECT probe_check('CROSS JOIN — декартово произведение 3 × 3 = 9',
                   (SELECT count(*) FROM customer c1 CROSS JOIN customer c2) = 9,
                   'строк: ' || (SELECT count(*) FROM customer c1 CROSS JOIN customer c2));

SELECT probe_check('self join находит пары из одного города, NULL не соединяется',
                   (SELECT count(*) FROM customer a JOIN customer b
                     ON a.city = b.city AND a.id < b.id) = 1,       -- только пара Анна-Борис
                   'пар: ' || (SELECT count(*) FROM customer a JOIN customer b
                     ON a.city = b.city AND a.id < b.id));

-- Соединение + агрегат: сумма заказов по клиентам, включая клиента без заказов.
SELECT probe_check('LEFT JOIN + GROUP BY: у клиента без заказов сумма NULL',
                   (SELECT coalesce(sum(o.total), 0) FROM customer c LEFT JOIN orders o ON o.customer_id = c.id
                     WHERE c.id = 3) = 0,                           -- coalesce спасает от NULL
                   'сумма Веры: ' || coalesce((SELECT sum(o.total) FROM customer c LEFT JOIN orders o ON o.customer_id = c.id
                     WHERE c.id = 3)::text, 'NULL'));


-- ---------- 3. Агрегаты, GROUP BY, HAVING ----------
SELECT probe_check('четыре агрегата по одним данным',
                   (SELECT count(*) || '/' || sum(total) || '/' || min(total) || '/' || max(total)
                      FROM orders) = '3/6800.00/300.00/5000.00',      -- 5000 + 1500 + 300
                   (SELECT count(*) || ' / ' || sum(total) || ' / ' || min(total) || ' / ' || max(total) FROM orders));

SELECT probe_check('GROUP BY + HAVING оставляет клиентов с двумя заказами',
                   (SELECT count(*) FROM (SELECT customer_id FROM orders GROUP BY customer_id
                                           HAVING count(*) >= 2) s) = 1,   -- только Анна
                   'групп: ' || (SELECT count(*) FROM (SELECT customer_id FROM orders GROUP BY customer_id
                                           HAVING count(*) >= 2) s));

SELECT probe_check('HAVING работает и без GROUP BY',
                   (SELECT count(*) FROM (SELECT 1 FROM orders HAVING count(*) > 2) s) = 1,   -- одна итоговая строка
                   'строк: ' || (SELECT count(*) FROM (SELECT 1 FROM orders HAVING count(*) > 2) s));

DO $$
BEGIN
    BEGIN
        PERFORM count(*) FROM orders WHERE count(*) > 1;      -- агрегат в WHERE недопустим
        PERFORM probe_check('агрегат в WHERE отклонён', false, 'запрос прошёл');
    EXCEPTION WHEN grouping_error THEN
        PERFORM probe_check('агрегат в WHERE отклонён', true, 'grouping_error: агрегаты живут в HAVING');
    END;
END $$;

SELECT probe_check('FILTER считает подмножество без второго запроса',
                   (SELECT count(*) FILTER (WHERE status = 'paid') FROM orders) = 2,   -- два оплаченных
                   'оплаченных: ' || (SELECT count(*) FILTER (WHERE status = 'paid') FROM orders));

SELECT probe_check('string_agg склеивает значения группы',
                   (SELECT string_agg(id::text, ',' ORDER BY id) FROM orders WHERE status = 'paid') = '10,11',
                   'склейка: ' || (SELECT string_agg(id::text, ',' ORDER BY id) FROM orders WHERE status = 'paid'));

SELECT probe_check('GROUP BY ROLLUP добавляет итоговую строку',
                   (SELECT count(*) FROM (SELECT status, sum(total) FROM orders GROUP BY ROLLUP (status)) s) = 3,   -- 2 статуса + итог
                   'строк: ' || (SELECT count(*) FROM (SELECT status, sum(total) FROM orders GROUP BY ROLLUP (status)) s));

SELECT probe_check('итоговая строка ROLLUP содержит общую сумму',
                   (SELECT sum(total) FROM orders GROUP BY ROLLUP (status)
                     HAVING grouping(status) = 1) = 6800,          -- grouping() = 1 в итоговой строке
                   'итог: ' || (SELECT sum(total) FROM orders GROUP BY ROLLUP (status) HAVING grouping(status) = 1));

-- ---------- 6. DISTINCT, DISTINCT ON, CASE ----------
SELECT probe_check('IN с подзапросом работает как список',
                   (SELECT count(*) FROM orders
                     WHERE customer_id IN (SELECT id FROM customer WHERE city = 'Москва')) = 3,   -- все три заказа
                   'строк: ' || (SELECT count(*) FROM orders
                     WHERE customer_id IN (SELECT id FROM customer WHERE city = 'Москва')));

SELECT probe_check('скалярный подзапрос отдаёт одно значение',
                   (SELECT (SELECT max(total) FROM orders)) = 5000,   -- 5000 — максимум по всем заказам
                   'max = ' || (SELECT (SELECT max(total) FROM orders)));

SELECT probe_check('DISTINCT убирает повторы значений',
                   (SELECT count(*) FROM (SELECT DISTINCT status FROM orders) s) = 2,   -- paid и new
                   'разных статусов: ' || (SELECT count(*) FROM (SELECT DISTINCT status FROM orders) s));

SELECT probe_check('DISTINCT ON берёт первую строку группы по ORDER BY',
                   (SELECT array_agg(id ORDER BY id) FROM (
                       SELECT DISTINCT ON (customer_id) id      -- один заказ на клиента
                       FROM orders
                       ORDER BY customer_id, total DESC         -- самый дорогой первым
                   ) s) = '{10,12}',                            -- 5000 у Анны, 300 у Бориса
                   'id: ' || (SELECT string_agg(id::text, ',' ORDER BY id) FROM (
                       SELECT DISTINCT ON (customer_id) id FROM orders
                       ORDER BY customer_id, total DESC) s));

SELECT probe_check('CASE в ORDER BY задаёт свой порядок статусов',
                   (SELECT id FROM orders
                     ORDER BY CASE status WHEN 'new' THEN 0 ELSE 1 END, id LIMIT 1) = 12,   -- new первым
                   'первый id: ' || (SELECT id FROM orders
                     ORDER BY CASE status WHEN 'new' THEN 0 ELSE 1 END, id LIMIT 1));

