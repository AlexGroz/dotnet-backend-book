-- ===== Стенд главы 3b «SQL: изменение данных и транзакции» =====
-- Проверяется поведение PostgreSQL 16, а не «так принято думать».

DROP SCHEMA IF EXISTS d CASCADE;                   -- чистая схема на каждый прогон
CREATE SCHEMA d;                                    -- своя схема для стенда
SET search_path TO d, public;                       -- объекты создаются в d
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

-- ---------- 4. Изменение данных ----------
CREATE TABLE cart (                                       -- корзина: id выдаёт СУБД
    id          bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,   -- суррогатный ключ
    customer_id int NOT NULL,                             -- чья корзина
    total       numeric(10,2) NOT NULL,                   -- сумма
    note        text                                      -- пометка
);

DO $$
DECLARE
    new_id bigint;                                        -- сюда попадёт id из RETURNING
BEGIN
    INSERT INTO cart (customer_id, total, note) VALUES (3, 100.00, 'первая')   -- Верe
    RETURNING id INTO new_id;                             -- RETURNING отдаёт вставленную строку
    PERFORM probe_check('INSERT ... RETURNING вернул id = 1', new_id = 1, 'id = ' || new_id);
END $$;

-- INSERT ... SELECT переносит результат запроса в другую таблицу.
INSERT INTO cart (customer_id, total, note)               -- те же колонки, но источник — orders
SELECT customer_id, total, 'из заказов ' || id            -- пометка на каждую строку
FROM orders WHERE status = 'paid';                        -- два оплаченных заказа

SELECT probe_check('INSERT ... SELECT перенёс 2 строки',
                   (SELECT count(*) FROM cart) = 3 AND (SELECT sum(total) FROM cart) = 6600.00,   -- 100 + 5000 + 1500
                   'строк: ' || (SELECT count(*) FROM cart) || ', сумма: ' || (SELECT sum(total) FROM cart));

DO $$
DECLARE
    updated int;                                          -- сколько строк обновил UPDATE
BEGIN
    UPDATE cart SET total = round(total * 0.9, 2)          -- скидка 10%
    WHERE customer_id = 1;                                -- только заказы Анны
    GET DIAGNOSTICS updated = ROW_COUNT;                   -- число обработанных строк
    PERFORM probe_check('UPDATE: число строк даёт GET DIAGNOSTICS',
                        updated = 2, 'обновлено строк: ' || updated);
END $$;

DO $$
BEGIN
    BEGIN
        UPDATE cart SET total = 1 RETURNING count(*);         -- агрегат в RETURNING недопустим
        PERFORM probe_check('агрегат в RETURNING отклонён', false, 'запрос прошёл');
    EXCEPTION WHEN grouping_error THEN
        PERFORM probe_check('агрегат в RETURNING отклонён', true, 'grouping_error');
    END;
END $$;

-- RETURNING отдаёт строки, поэтому агрегировать их нужно снаружи — через CTE.
WITH upd AS (                                              -- CTE оборачивает UPDATE
    UPDATE cart SET note = 'скидка'                        -- помечаем строки
    WHERE customer_id = 1
    RETURNING id                                           -- по строке на каждую обновлённую запись
)
SELECT probe_check('UPDATE ... RETURNING + CTE: видно, какие строки обновлены',
                   (SELECT count(*) FROM upd) = 2,          -- две строки Анны
                   'id: ' || (SELECT string_agg(id::text, ',' ORDER BY id) FROM upd));

-- UPDATE ... FROM обновляет одну таблицу данными из другой.
UPDATE cart c                                              -- что обновляем
SET note = cu.name                                         -- чем: именем клиента
FROM customer cu                                           -- откуда
WHERE cu.id = c.customer_id AND c.note = 'скидка';         -- какие строки

SELECT probe_check('UPDATE ... FROM подставил имена клиентов',
                   (SELECT count(*) FROM cart WHERE note = 'Анна') = 2,   -- две строки Анны
                   'строк с note = Анна: ' || (SELECT count(*) FROM cart WHERE note = 'Анна'));

DO $$
DECLARE
    deleted int;                                          -- сколько строк удалили
BEGIN
    DELETE FROM cart WHERE customer_id = 3;                -- убираем строку Веры
    GET DIAGNOSTICS deleted = ROW_COUNT;                  -- снова ROW_COUNT
    PERFORM probe_check('DELETE: GET DIAGNOSTICS показывает 1', deleted = 1, 'удалено: ' || deleted);
END $$;

-- DELETE ... RETURNING тоже отдаёт строки: их можно сохранить в другую таблицу.
CREATE TABLE cart_archive (id bigint, total numeric(10,2));   -- архив удалённого
WITH gone AS (
    DELETE FROM cart WHERE customer_id = 1                -- удаляем строки Анны
    RETURNING id, total                                   -- что именно удалили
)
INSERT INTO cart_archive SELECT id, total FROM gone;      -- и складываем в архив

SELECT probe_check('DELETE ... RETURNING + CTE сохранил 2 строки в архив',
                   (SELECT count(*) FROM cart_archive) = 2 AND (SELECT count(*) FROM cart) = 0,   -- корзина пуста
                   'в архиве: ' || (SELECT count(*) FROM cart_archive) || ', в корзине: ' || (SELECT count(*) FROM cart));

-- ---------- 5. UPSERT, транзакции, DISTINCT ----------
CREATE TABLE stock (
    sku text PRIMARY KEY,                                  -- артикул
    qty int  NOT NULL CHECK (qty >= 0)                     -- остаток
);

DO $$
DECLARE
    inserted boolean;                                      -- xmax = 0 → строка вставлена
    cur      int;                                          -- итоговый остаток
BEGIN
    INSERT INTO stock (sku, qty) VALUES ('A-1', 5)          -- первая вставка артикула
    ON CONFLICT (sku) DO UPDATE SET qty = stock.qty + EXCLUDED.qty   -- при конфликте — прибавить
    RETURNING (xmax = 0), qty INTO inserted, cur;          -- xmax = 0 только у новой строки
    PERFORM probe_check('первый UPSERT вставил: xmax = 0, qty = 5',
                        inserted AND cur = 5, 'xmax = 0: ' || inserted || ', qty = ' || cur);
END $$;

DO $$
DECLARE
    inserted boolean;                                      -- теперь xmax <> 0
    cur      int;                                          -- 5 + 3
BEGIN
    INSERT INTO stock (sku, qty) VALUES ('A-1', 3)          -- тот же артикул
    ON CONFLICT (sku) DO UPDATE SET qty = stock.qty + EXCLUDED.qty
    RETURNING (xmax = 0), qty INTO inserted, cur;          -- строка обновлена, а не вставлена
    PERFORM probe_check('второй UPSERT обновил: xmax <> 0, qty = 8',
                        (NOT inserted) AND cur = 8, 'xmax = 0: ' || inserted || ', qty = ' || cur);
END $$;

DO $$
DECLARE
    affected int;                                          -- сколько строк затронул INSERT
BEGIN
    INSERT INTO stock (sku, qty) VALUES ('A-1', 100) ON CONFLICT (sku) DO NOTHING;   -- молча пропускаем
    GET DIAGNOSTICS affected = ROW_COUNT;                  -- 0 строк
    PERFORM probe_check('ON CONFLICT DO NOTHING оставил qty = 8',
                        affected = 0 AND (SELECT qty FROM stock WHERE sku = 'A-1') = 8,
                        'затронуто: ' || affected || ', qty = ' || (SELECT qty FROM stock WHERE sku = 'A-1'));
END $$;

BEGIN;                                                     -- явная транзакция
INSERT INTO stock (sku, qty) VALUES ('B-2', 1);            -- изменение внутри транзакции
ROLLBACK;                                                  -- отменяем всё

SELECT probe_check('ROLLBACK отменил вставку',
                   (SELECT count(*) FROM stock WHERE sku = 'B-2') = 0,   -- строки нет
                   'строк B-2: ' || (SELECT count(*) FROM stock WHERE sku = 'B-2'));

BEGIN;                                                     -- вторая транзакция
INSERT INTO stock (sku, qty) VALUES ('C-3', 1);            -- это останется
SAVEPOINT sp;                                              -- точка сохранения
INSERT INTO stock (sku, qty) VALUES ('D-4', 1);            -- это откатим
ROLLBACK TO SAVEPOINT sp;                                  -- откат до точки
COMMIT;                                                    -- фиксируем только C-3

SELECT probe_check('SAVEPOINT откатил только часть транзакции',
                   (SELECT count(*) FROM stock WHERE sku IN ('C-3', 'D-4')) = 1,   -- остался только C-3
                   'строк C-3/D-4: ' || (SELECT count(*) FROM stock WHERE sku IN ('C-3', 'D-4')));
