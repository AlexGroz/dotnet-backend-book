-- ===== Стенд главы 2 «Реляционная модель: таблицы, ключи, связи» =====
-- Каждый прогон начинается с чистой схемы, поэтому результат воспроизводим.

DROP SCHEMA IF EXISTS m CASCADE;                  -- убираем всё, что осталось от прошлого прогона
CREATE SCHEMA m;                                   -- своя схема, чтобы не мешать другим стендам
SET search_path TO m, public;                      -- дальше объекты создаются в m без префикса
SET client_min_messages TO NOTICE;                 -- показываем сообщения ok/ПРОВАЛ

-- Функция проверки: печатает ok, а при провале бросает исключение (psql выйдет с кодом ошибки).
CREATE OR REPLACE FUNCTION probe_check(p_name text, p_ok boolean, p_detail text DEFAULT '')
RETURNS void AS $$
BEGIN
    IF p_ok THEN
        RAISE NOTICE 'ok % %', p_name, p_detail;               -- успех: одна строка в выводе
    ELSE
        RAISE EXCEPTION 'ПРОВАЛ: % %', p_name, p_detail;       -- провал: роняем прогон
    END IF;
END;
$$ LANGUAGE plpgsql;

-- ---------- 1. Строка — это множество, порядок не определён ----------
CREATE TABLE t_order (id int PRIMARY KEY);         -- таблица без индексов, только heap
INSERT INTO t_order VALUES (1), (2), (3);          -- три строки подряд

SELECT probe_check('свежая таблица отдаёт строки в порядке вставки',
             (SELECT array_agg(id) FROM t_order) = '{1,2,3}',            -- пока совпадает
             (SELECT array_agg(id)::text FROM t_order));

DELETE FROM t_order WHERE id = 1;                  -- строка помечена мёртвой, место не освободилось
INSERT INTO t_order VALUES (4);                    -- новая строка получает новый item pointer

SELECT probe_check('после DELETE + INSERT порядок стал 2,3,4',
             (SELECT array_agg(id) FROM t_order) = '{2,3,4}',            -- старая строка «уехала»
             (SELECT array_agg(id)::text FROM t_order));

SELECT probe_check('ORDER BY id возвращает 1-2-3-4 независимо от heap',
             (SELECT array_agg(id ORDER BY id) FROM t_order) = '{2,3,4}', -- явная сортировка
             (SELECT array_agg(id ORDER BY id)::text FROM t_order));

-- ---------- 2. Первичный ключ ----------
CREATE TABLE t_pk (id int PRIMARY KEY, v text);    -- PRIMARY KEY = NOT NULL + UNIQUE + индекс
INSERT INTO t_pk VALUES (1, 'a');                  -- одна строка

DO $$
BEGIN
    BEGIN
        INSERT INTO t_pk VALUES (1, 'duplicate');  -- тот же id
        PERFORM probe_check('дубликат PK отклонён', false, 'вставка прошла');
    EXCEPTION WHEN unique_violation THEN
        PERFORM probe_check('дубликат PK отклонён', true, 'unique_violation');
    END;
END $$;

DO $$
BEGIN
    BEGIN
        INSERT INTO t_pk VALUES (NULL, 'null');    -- NULL в PK
        PERFORM probe_check('NULL в PK отклонён', false, 'вставка прошла');
    EXCEPTION WHEN not_null_violation THEN
        PERFORM probe_check('NULL в PK отклонён', true, 'not_null_violation');
    END;
END $$;

-- ---------- 3. UNIQUE и NULL: сколько NULL допускает уникальный индекс ----------
CREATE TABLE t_u (email text UNIQUE);              -- обычный уникальный индекс
INSERT INTO t_u VALUES (NULL), (NULL);             -- два «неизвестных» адреса

SELECT probe_check('UNIQUE по умолчанию допускает много NULL',
             (SELECT count(*) FROM t_u) = 2,       -- обе строки вставились
             'строк: ' || (SELECT count(*) FROM t_u));

CREATE TABLE t_u2 (email text UNIQUE NULLS NOT DISTINCT);   -- поведение с PostgreSQL 15
DO $$
BEGIN
    BEGIN
        INSERT INTO t_u2 VALUES (NULL), (NULL);    -- второй NULL должен упасть
        PERFORM probe_check('NULLS NOT DISTINCT запрещает второй NULL', false, 'вставка прошла');
    EXCEPTION WHEN unique_violation THEN
        PERFORM probe_check('NULLS NOT DISTINCT запрещает второй NULL', true, 'unique_violation');
    END;
END $$;

-- ---------- 4. Внешний ключ и виды связей ----------
CREATE TABLE customer (
    id   bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,   -- суррогатный ключ, значение даёт СУБД
    email text NOT NULL UNIQUE,                             -- натуральный ключ + уникальность
    name  text NOT NULL                                     -- имя
);

CREATE TABLE customer_profile (
    customer_id bigint PRIMARY KEY REFERENCES customer(id) ON DELETE CASCADE,   -- 1:1: PK = FK
    bio         text                                                            -- данные профиля
);

CREATE TABLE product (
    id    bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,   -- ключ товара
    title text   NOT NULL,                                   -- название
    price numeric(12,2) NOT NULL CHECK (price > 0)           -- цена строго положительная
);

CREATE TABLE orders (
    id          bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,             -- ключ заказа
    customer_id bigint NOT NULL REFERENCES customer(id) ON DELETE RESTRICT,  -- 1:N, удалять запрещено
    total       numeric(12,2) NOT NULL CHECK (total >= 0),                   -- сумма
    created_at  timestamptz NOT NULL DEFAULT now()                           -- когда создан
);

CREATE TABLE order_item (
    order_id   bigint NOT NULL REFERENCES orders(id)  ON DELETE CASCADE,     -- часть заказа
    product_id bigint NOT NULL REFERENCES product(id) ON DELETE RESTRICT,    -- товар из справочника
    qty        int    NOT NULL CHECK (qty > 0),                              -- количество
    PRIMARY KEY (order_id, product_id)                                       -- составной PK: одна строка на пару
);

INSERT INTO customer (email, name) VALUES ('anna@example.com', 'Анна');      -- id = 1
INSERT INTO customer (email, name) VALUES ('boris@example.com', 'Борис');    -- id = 2
INSERT INTO customer_profile (customer_id, bio) VALUES (1, 'любит SQL');     -- профиль Анны

DO $$
BEGIN
    BEGIN
        INSERT INTO orders (customer_id, total) VALUES (999, 100);           -- клиента 999 нет
        PERFORM probe_check('заказ без клиента отклонён', false, 'вставка прошла');
    EXCEPTION WHEN foreign_key_violation THEN
        PERFORM probe_check('заказ без клиента отклонён', true, 'foreign_key_violation');
    END;
END $$;

DO $$
BEGIN
    BEGIN
        INSERT INTO customer_profile (customer_id, bio) VALUES (1, 'второй'); -- второй профиль Анны
        PERFORM probe_check('второй профиль тому же клиенту отклонён', false, 'вставка прошла');
    EXCEPTION WHEN unique_violation THEN
        PERFORM probe_check('второй профиль тому же клиенту отклонён', true, 'PK не даёт 1:N вместо 1:1');
    END;
END $$;

INSERT INTO orders (customer_id, total) VALUES (1, 5000), (1, 1500), (2, 300);   -- три заказа

-- Неудачная вставка выше израсходовала значение identity: номера начинаются с 2.
SELECT probe_check('identity не откатывается: 3 заказа, а max(id) = 4',
                   (SELECT count(*) FROM orders) = 3 AND (SELECT max(id) FROM orders) = 4,   -- дырка в нумерации
                   'заказов ' || (SELECT count(*) FROM orders) || ', max(id) = ' || (SELECT max(id) FROM orders));

SELECT probe_check('связь 1:N посчитана через GROUP BY',
                   (SELECT count(*) FROM orders WHERE customer_id = 1) = 2,        -- у Анны два заказа
                   'заказов у Анны: ' || (SELECT count(*) FROM orders WHERE customer_id = 1));

INSERT INTO product (title, price) VALUES ('Клавиатура', 4000), ('Мышь', 900);    -- два товара

-- Ключи заказов заранее неизвестны, поэтому берём их подзапросом, а не константой.
INSERT INTO order_item (order_id, product_id, qty)
SELECT o.id, p.id, CASE p.title WHEN 'Клавиатура' THEN 1 ELSE 2 END   -- 1 клавиатура и 2 мыши
FROM (SELECT min(id) AS id FROM orders) o                             -- первый по номеру заказ
CROSS JOIN product p;                                                 -- оба товара

SELECT probe_check('связь M:N живёт в таблице-связке',
                   (SELECT count(*) FROM order_item) = 2,                 -- две позиции = два товара
                   'позиций: ' || (SELECT count(*) FROM order_item));

DO $$
BEGIN
    BEGIN
        DELETE FROM product WHERE title = 'Клавиатура';          -- товар уже есть в заказе
        PERFORM probe_check('RESTRICT не даёт удалить товар из заказа', false, 'удаление прошло');
    EXCEPTION WHEN foreign_key_violation THEN
        PERFORM probe_check('RESTRICT не даёт удалить товар из заказа', true, 'foreign_key_violation');
    END;
END $$;

DELETE FROM orders WHERE id = (SELECT min(id) FROM orders);      -- удаляем заказ вместе с позициями
SELECT probe_check('CASCADE удаляет позиции вместе с заказом',
                   (SELECT count(*) FROM order_item) = 0,        -- позиции ушли вместе с заказом
                   'позиций после удаления заказа: ' || (SELECT count(*) FROM order_item));

DO $$
BEGIN
    BEGIN
        INSERT INTO product (title, price) VALUES ('Брак', -1);  -- нарушаем CHECK
        PERFORM probe_check('CHECK отклоняет отрицательную цену', false, 'вставка прошла');
    EXCEPTION WHEN check_violation THEN
        PERFORM probe_check('CHECK отклоняет отрицательную цену', true, 'check_violation');
    END;
END $$;




-- ---------- 5. Нормализация: аномалии на ненормализованной таблице ----------
ALTER TABLE customer ADD COLUMN city text;                  -- город клиента: одно место хранения

CREATE TABLE order_denorm (                                 -- «как в Excel»: всё в одной таблице
    order_id      int,                                      -- номер заказа
    customer_name text,                                     -- имя клиента повторяется в каждой строке
    customer_city text,                                     -- город тоже повторяется
    product       text                                      -- товар
);
INSERT INTO order_denorm VALUES
    (1, 'Анна',  'Москва', 'Клавиатура'),                   -- заказ 1
    (2, 'Анна',  'Москва', 'Мышь'),                         -- заказ 2: город записан снова
    (3, 'Анна',  'Москва', 'Монитор');                      -- заказ 3: город записан снова

UPDATE order_denorm SET customer_city = 'Санкт-Петербург' WHERE order_id = 1;   -- «Анна переехала»

SELECT probe_check('аномалия обновления: город разошёлся по строкам',
                   (SELECT count(DISTINCT customer_city) FROM order_denorm) = 2,   -- Москва и Петербург
                   'разных городов у одного клиента: ' || (SELECT count(DISTINCT customer_city) FROM order_denorm));

DELETE FROM order_denorm WHERE customer_name = 'Анна';      -- ушли все заказы Анны

SELECT probe_check('аномалия удаления: вместе с заказами исчез клиент',
                   (SELECT count(*) FROM order_denorm WHERE customer_name = 'Анна') = 0,   -- клиента нет
                   'строк Анны осталось: ' || (SELECT count(*) FROM order_denorm WHERE customer_name = 'Анна'));

SELECT probe_check('в нормализованной схеме клиент живёт отдельно',
                   (SELECT count(*) FROM customer WHERE email = 'anna@example.com') = 1,    -- Анна на месте
                   'Анна в customer: ' || (SELECT count(*) FROM customer WHERE email = 'anna@example.com'));

-- Откат транзакции строку убирает, а выданный номер — нет.
BEGIN;                                                     -- транзакция, которую откатим
INSERT INTO orders (customer_id, total) VALUES (1, 1);     -- занимает номер 5
ROLLBACK;                                                  -- строки нет, номер израсходован

SELECT probe_check('ROLLBACK не возвращает номер identity',
                   (SELECT count(*) FROM orders) = 2                 -- осталось 2 заказа после CASCADE-теста
                   AND (SELECT last_value FROM orders_id_seq) = 5,   -- счётчик ушёл вперёд
                   'заказов: ' || (SELECT count(*) FROM orders) || ', last_value = '
                   || (SELECT last_value FROM orders_id_seq));

INSERT INTO customer (email, name, city) VALUES ('vera@example.com', 'Вера', 'Казань');   -- клиент без заказов

SELECT probe_check('аномалия вставки: в 3НФ клиента можно завести без заказа',
                   (SELECT count(*) FROM customer c              -- новых клиентов считаем по отсутствию заказов
                     WHERE NOT EXISTS (SELECT 1 FROM orders o WHERE o.customer_id = c.id)) = 1,   -- Вера без заказов
                   'клиентов без заказов: ' || (SELECT count(*) FROM customer c
                     WHERE NOT EXISTS (SELECT 1 FROM orders o WHERE o.customer_id = c.id)));

-- В ненормализованной таблице клиента без заказа приходится хранить строкой без товара.
INSERT INTO order_denorm VALUES (NULL, 'Вера', 'Казань', NULL);   -- заказа нет, товара нет

SELECT probe_check('в ненормализованной таблице клиент без заказа — строка-мусор',
                   (SELECT count(*) FROM order_denorm WHERE order_id IS NULL) = 1,   -- строка есть, заказа нет
                   'строк без заказа: ' || (SELECT count(*) FROM order_denorm WHERE order_id IS NULL));

-- ---------- 6. NULL: трёхзначная логика ----------
SELECT probe_check('NULL = NULL даёт NULL, а не true',
                   (NULL::int = NULL::int) IS NULL,            -- сравнение с NULL неопределено
                   'результат: ' || coalesce((NULL::int = NULL::int)::text, 'NULL'));

CREATE TABLE t_null (id int PRIMARY KEY, score int);           -- часть оценок неизвестна
INSERT INTO t_null VALUES (1, 10), (2, NULL), (3, 30), (4, NULL);

SELECT probe_check('count(*) считает строки, count(col) — известные значения',
                   (SELECT count(*) FROM t_null) = 4 AND (SELECT count(score) FROM t_null) = 2,   -- 4 против 2
                   'count(*) = ' || (SELECT count(*) FROM t_null) || ', count(score) = ' || (SELECT count(score) FROM t_null));

SELECT probe_check('sum игнорирует NULL: 10 + 30 = 40',
                   (SELECT sum(score) FROM t_null) = 40,       -- NULL не участвует
                   'sum = ' || (SELECT sum(score) FROM t_null));

SELECT probe_check('sum пустого множества = NULL, а не 0',
                   (SELECT sum(score) FROM t_null WHERE false) IS NULL,   -- «нет данных» ≠ «ноль»
                   'sum без строк: ' || coalesce((SELECT sum(score) FROM t_null WHERE false)::text, 'NULL'));

SELECT probe_check('avg делит на число известных значений, а не на все строки',
                   (SELECT avg(score) FROM t_null) = 20,       -- (10 + 30) / 2, а не / 4
                   'avg = ' || (SELECT avg(score) FROM t_null));

SELECT probe_check('WHERE score <> 30 не возвращает строки с NULL',
                   (SELECT count(*) FROM t_null WHERE score <> 30) = 1,   -- только score = 10
                   'строк: ' || (SELECT count(*) FROM t_null WHERE score <> 30));

SELECT probe_check('DISTINCT считает NULL одинаковыми',
                   (SELECT count(*) FROM (SELECT DISTINCT score FROM t_null) s) = 3,   -- 10, 30 и NULL
                   'различных значений: ' || (SELECT count(*) FROM (SELECT DISTINCT score FROM t_null) s));

SELECT probe_check('count(DISTINCT) игнорирует NULL',
                   (SELECT count(DISTINCT score) FROM t_null) = 2,   -- только 10 и 30
                   'различных известных: ' || (SELECT count(DISTINCT score) FROM t_null));

SELECT probe_check('col <> 30 OR col IS NULL — это уже два условия',
                   (SELECT count(*) FROM t_null WHERE score <> 30 OR score IS NULL) = 3,   -- 10 и два NULL
                   'строк: ' || (SELECT count(*) FROM t_null WHERE score <> 30 OR score IS NULL));

SELECT probe_check('IS DISTINCT FROM считает NULL обычным значением',
                   (SELECT count(*) FROM t_null WHERE score IS DISTINCT FROM 30) = 3,   -- 10 и два NULL
                   'строк: ' || (SELECT count(*) FROM t_null WHERE score IS DISTINCT FROM 30));

