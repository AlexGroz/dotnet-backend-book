#!/usr/bin/env bash
# Стенд главы 26a «Репликация PostgreSQL»: primary + streaming standby в Docker (postgres:16).
# Проверяет: standby в recovery и только для чтения, streaming и sync_state, детерминированное
# отставание (пауза replay), синхронный коммит и hot_standby_feedback.
set -uo pipefail

NET=pgrep-net                                        # docker-сеть стенда
PRIMARY=pgrep-primary                                # контейнер мастера
STANDBY=pgrep-standby                                # контейнер реплики
IMAGE=postgres:16                                    # образ, на котором проверялись главы
DB=probe                                             # база стенда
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

pq() { docker exec "$PRIMARY" psql -U postgres -d "$DB" -A -t -q "$@"; }   # запрос к мастеру
sq() { docker exec "$STANDBY" psql -U postgres -d "$DB" -A -t -q "$@"; }   # запрос к реплике

# --- чистка прошлых запусков и подъём пары ---
docker rm -f "$PRIMARY" "$STANDBY" >/dev/null 2>&1   # убрать контейнеры прошлого прогона
docker network rm "$NET" >/dev/null 2>&1             # убрать сеть прошлого прогона
docker network create "$NET" >/dev/null              # своя сеть стенда
trap 'docker rm -f "$PRIMARY" "$STANDBY" >/dev/null 2>&1; docker network rm "$NET" >/dev/null 2>&1' EXIT   # уборка при выходе

docker run -d --rm --name "$PRIMARY" --network "$NET" \
    -e POSTGRES_PASSWORD=secret -e POSTGRES_DB="$DB" "$IMAGE" \
    -c wal_level=replica -c max_wal_senders=10 -c hot_standby=on >/dev/null   # мастер: WAL для реплик и hot standby

for _ in $(seq 1 30); do                             # ждём готовности мастера (до 30 с)
    docker exec "$PRIMARY" pg_isready -U postgres -d "$DB" >/dev/null 2>&1 && break
    sleep 1
done

pq -c "CREATE ROLE replicator WITH REPLICATION LOGIN PASSWORD 'secret'" >/dev/null   # роль для pg_basebackup
docker exec "$PRIMARY" bash -c "echo 'host replication all all scram-sha-256' >> /var/lib/postgresql/data/pg_hba.conf && psql -U postgres -q -c 'select pg_reload_conf()'" >/dev/null   # разрешаем подключение репликации

docker run -d --rm --name "$STANDBY" --network "$NET" --user postgres "$IMAGE" bash -c \
  'until pg_isready -h pgrep-primary -U postgres >/dev/null 2>&1; do sleep 1; done; PGPASSWORD=secret pg_basebackup -h pgrep-primary -U replicator -D /var/lib/postgresql/data -Fp -Xs -R && exec docker-entrypoint.sh postgres' >/dev/null   # реплика: базовая копия и старт в recovery

for _ in $(seq 1 60); do                             # ждём, пока реплика начнёт отвечать (до 60 с)
    [ "$(sq -c 'select 1' 2>/dev/null)" = "1" ] && break
    sleep 1
done
sleep 2                                              # даём pg_stat_replication заполниться

# --- проверки ---
check "primary не в recovery, реплика в recovery" "f/t" \
    "$(pq -c 'select pg_is_in_recovery()')/$(sq -c 'select pg_is_in_recovery()')"   # f/t — реплика восстанавливается из WAL

check "реплика стримит и по умолчанию асинхронна" "streaming/async" \
    "$(pq -c "select state||'/'||sync_state from pg_stat_replication")"               # строка в pg_stat_replication

ro=$(printf '%s\n' '\set VERBOSITY verbose' 'create table ro(id int);' | docker exec -i "$STANDBY" psql -U postgres -d "$DB" 2>&1 | grep -o '25006' | head -n 1)   # код ошибки записи на реплику
check "реплика только для чтения: CREATE TABLE отвергнут" "25006" "$ro"               # 25006 = read_only_sql_transaction

sq -c 'select pg_wal_replay_pause()' >/dev/null                                        # останавливаем применение WAL на реплике
pq -c 'create table t1(id int primary key); insert into t1 values (1)' >/dev/null      # пишем на мастере
absent=$(sq -c "select coalesce(to_regclass('t1')::text, 'НЕТ')")                      # реплика таблицу ещё не видит
check "пока replay на паузе, таблицы на реплике нет" "НЕТ" "$absent"                   # так выглядит «404 из-за отставания»

sq -c 'select pg_wal_replay_resume()' >/dev/null                                       # возобновляем применение WAL
for _ in $(seq 1 50); do                                                               # ждём появления строки (до 10 с)
    [ "$(sq -c 'select count(*) from t1' 2>/dev/null)" = "1" ] && break
    sleep 0.2
done
check "после resume строка доехала до реплики" "1" "$(sq -c 'select count(*) from t1')"  # отставание конечно

pq -c "ALTER SYSTEM SET synchronous_standby_names = '*'" >/dev/null                    # делаем реплику синхронной
pq -c 'select pg_reload_conf()' >/dev/null                                             # перечитываем конфигурацию
for _ in $(seq 1 30); do                                                               # ждём смены sync_state (до 15 с)
    [ "$(pq -c 'select sync_state from pg_stat_replication')" = "sync" ] && break
    sleep 0.5
done
check "с synchronous_standby_names = '*' реплика становится sync" "sync" \
    "$(pq -c 'select sync_state from pg_stat_replication')"                            # подтверждение ждём от реплики

check "synchronous_commit по умолчанию" "on" "$(pq -c 'show synchronous_commit')"      # коммит ждёт синхронную реплику

docker exec -d "$STANDBY" psql -U postgres -d "$DB" -c 'BEGIN; SELECT count(*) FROM t1; SELECT pg_sleep(6); COMMIT;' >/dev/null   # долгое чтение на реплике
sleep 2                                                                                # транзакция уже держит снимок
check "hot_standby_feedback off: backend_xmin пуст" "NULL" \
    "$(pq -c "select coalesce(backend_xmin::text, 'NULL') from pg_stat_replication")"  # мастер не знает горизонт реплики
sleep 5                                                                                # ждём конца первой транзакции

sq -c 'ALTER SYSTEM SET hot_standby_feedback = on' >/dev/null                         # включаем обратную связь
sq -c 'select pg_reload_conf()' >/dev/null                                             # перечитываем конфигурацию на реплике
sleep 1                                                                                # даём настройке примениться
docker exec -d "$STANDBY" psql -U postgres -d "$DB" -c 'BEGIN; SELECT count(*) FROM t1; SELECT pg_sleep(6); COMMIT;' >/dev/null   # снова долгое чтение
sleep 2                                                                                # снимок взят
check "hot_standby_feedback on: backend_xmin заполнен" "есть" \
    "$(pq -c "select case when backend_xmin is null then 'NULL' else 'есть' end from pg_stat_replication")"   # мастер видит горизонт

sleep 5                                                                                # ждём конца второй транзакции
sq -c 'select pg_promote()' >/dev/null                                                 # переводим реплику в мастер
for _ in $(seq 1 30); do                                                               # ждём выхода из recovery (до 15 с)
    [ "$(sq -c 'select pg_is_in_recovery()')" = "f" ] && break
    sleep 0.5
done
check "pg_promote() выводит реплику из recovery" "f" "$(sq -c 'select pg_is_in_recovery()')"   # бывшая реплика — новый мастер
write=$(sq -c 'create table after_promote(id int); insert into after_promote values (7); select count(*) from after_promote' 2>&1 | tail -n 1)   # запись на новом мастере
check "после promote запись разрешена" "1" "$write"                                    # read-only снят

printf 'Проверок: %d, расхождений: %d\n' "$PASS" "$FAIL"                              # итог прогона
[ "$FAIL" -eq 0 ]                                                                      # код возврата: 1 при любом расхождении

