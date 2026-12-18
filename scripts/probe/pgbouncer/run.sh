#!/usr/bin/env bash
# Стенд главы 32a «PgBouncer и Transaction Pooling»: postgres:16 + edoburu/pgbouncer в Docker.
# Проверяет: подключение через пулер, режим transaction, ограничение серверных соединений,
# «перетекание» временных таблиц между клиентами и потерю prepared statement.
set -uo pipefail

NET=pgb-net                                          # docker-сеть стенда
PG=pgb-pg                                            # контейнер PostgreSQL
PGB=pgb                                              # контейнер PgBouncer
PASS=0                                               # сколько проверок прошло
FAIL=0                                               # сколько расхождений

check() {                                            # check «имя» «ожидание» «факт»
    local name=$1 want=$2 got=$3                     # аргументы функции
    if [ "$want" = "$got" ]; then                    # факт совпал с ожиданием
        printf 'ok     | %s | %s\n' "$name" "$got"   # строка результата
        PASS=$((PASS + 1))                           # плюс одна проверка
    else                                             # не совпал
        printf 'ПРОВАЛ | %s | ожидали %s, получили %s\n' "$name" "$want" "$got"
        FAIL=$((FAIL + 1))                           # плюс одно расхождение
    fi
}

pbc() { docker exec -e PGPASSWORD=secret "$PG" psql -h "$PGB" -U postgres -d probe -A -t -q "$@"; }   # клиент через PgBouncer
pgc() { docker exec "$PG" psql -U postgres -d probe -A -t -q "$@"; }                                 # напрямую в PostgreSQL
adm() { docker exec -e PGPASSWORD=secret "$PG" psql -h "$PGB" -U postgres -d pgbouncer -A -t -q "$@"; }   # админ-консоль PgBouncer

# --- чистка прошлых запусков и подъём пары ---
docker rm -f "$PG" "$PGB" >/dev/null 2>&1            # убрать контейнеры прошлого прогона
docker network rm "$NET" >/dev/null 2>&1             # убрать сеть прошлого прогона
docker network create "$NET" >/dev/null              # своя сеть стенда
trap 'docker rm -f "$PG" "$PGB" >/dev/null 2>&1; docker network rm "$NET" >/dev/null 2>&1' EXIT   # уборка при выходе

docker run -d --rm --name "$PG" --network "$NET" \
    -e POSTGRES_PASSWORD=secret -e POSTGRES_DB=probe postgres:16 >/dev/null   # сам PostgreSQL

for _ in $(seq 1 30); do                             # ждём готовности PostgreSQL (до 30 с)
    docker exec "$PG" pg_isready -U postgres -d probe >/dev/null 2>&1 && break
    sleep 1
done

docker run -d --rm --name "$PGB" --network "$NET" \
    -e DB_HOST="$PG" -e DB_USER=postgres -e DB_PASSWORD=secret -e DB_NAME=probe \
    -e POOL_MODE=transaction -e AUTH_TYPE=scram-sha-256 -e DEFAULT_POOL_SIZE=2 \
    edoburu/pgbouncer >/dev/null                     # пулер: transaction-режим, пул из двух соединений

for _ in $(seq 1 30); do                             # ждём, пока PgBouncer начнёт пускать клиентов
    [ "$(pbc -c 'select 1' 2>/dev/null)" = "1" ] && break
    sleep 1
done

# --- проверки ---
check "клиент подключается через PgBouncer" "1" "$(pbc -c 'select 1')"                # пулер пускает клиента к базе

mode=$(adm -c 'show config' | grep '^pool_mode' | cut -d'|' -f2)                       # текущий режим пулирования
check "режим пулирования — transaction" "transaction" "$mode"                          # одна серверная транзакция на клиента

prep=$(adm -c 'show config' | grep '^max_prepared_statements' | cut -d'|' -f2)         # настройка prepared statements пулера
if [ "${prep:-0}" -gt 0 ] 2>/dev/null; then prepared=да; else prepared=нет; fi         # больше нуля — пулер умеет их отслеживать
printf '    info | max_prepared_statements = %s\n' "$prep"                               # значение настройки в прогоне
check "PgBouncer знает настройку max_prepared_statements" "да" "$prepared"             # протокольные prepared statements, не SQL PREPARE

pbc -c 'CREATE TEMP TABLE tt(id int); INSERT INTO tt VALUES (1)' >/dev/null            # первый клиент создал temp-таблицу
leak=$(pbc -c 'SELECT count(*) FROM tt' 2>&1 | tail -n 1)                              # второй клиент читает её же
check "temp-таблица одного клиента видна другому" "1" "$leak"                         # состояние сессии осталось на соединении

dup=$(pbc -c 'CREATE TEMP TABLE tt(id int)' 2>&1 | grep -o 'already exists' | head -n 1)   # второй клиент создаёт ту же таблицу
check "повторное создание той же temp-таблицы — already exists" "already exists" "$dup"   # имя уже занято на этом соединении

pbc -c 'PREPARE p1(int) AS SELECT $1' >/dev/null                                       # prepared statement в одном клиенте
docker exec -d -e PGPASSWORD=secret "$PG" psql -h "$PGB" -U postgres -d probe -c 'BEGIN; SELECT pg_sleep(4); COMMIT;' >/dev/null   # занимаем это серверное соединение
sleep 1                                                                                # соединение точно занято
stmt=$(pbc -c 'EXECUTE p1(1)' 2>&1 | grep -o 'prepared statement "p1" does not exist' | head -n 1)   # выполняем из другого соединения
check "prepared statement теряется на другом соединении пула" 'prepared statement "p1" does not exist' "$stmt"   # так выглядит ловушка
sleep 4                                                                                # ждём конца транзакции-держателя

for _ in 1 2 3 4 5; do                                                                 # пять клиентов одновременно
    docker exec -d -e PGPASSWORD=secret "$PG" psql -h "$PGB" -U postgres -d probe -c 'BEGIN; SELECT pg_sleep(4); COMMIT;' >/dev/null
done
sleep 1.5                                                                              # клиенты уже в транзакциях
conns=$(pgc -c "select count(*) from pg_stat_activity where datname = 'probe' and backend_type = 'client backend' and application_name = 'psql' and pid <> pg_backend_pid()")   # серверные соединения к PostgreSQL
check "пять клиентов — не больше двух соединений к PostgreSQL" "2" "$conns"           # пул ограничен DEFAULT_POOL_SIZE=2
sleep 4                                                                                # даём клиентам завершиться

printf 'Проверок: %d, расхождений: %d\n' "$PASS" "$FAIL"                              # итог прогона
[ "$FAIL" -eq 0 ]                                                                      # код возврата: 1 при любом расхождении

