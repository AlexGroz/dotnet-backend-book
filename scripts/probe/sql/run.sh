#!/usr/bin/env bash
# Стенд SQL-глав: поднимает postgres:16 в Docker и прогоняет .sql файлы с проверками.
# Запуск: scripts/probe/sql/run.sh   (нужен только docker, локальный psql не требуется)

set -uo pipefail                                          # без -e: собираем итог по всем файлам
IMAGE=postgres:16                                         # образ, на котором проверялись главы
CONTAINER=sqlprobe                                        # имя контейнера стенда
DB=probe                                                  # база, которую создаём при старте
PASS=0                                                    # сколько проверок прошло
FAIL=0                                                    # сколько расхождений

# 1. Поднять контейнер, если он ещё не запущен.
if ! docker ps --format '{{.Names}}' | grep -qx "$CONTAINER"; then
    docker run -d --rm --name "$CONTAINER" \
        -e POSTGRES_PASSWORD=secret \
        -e POSTGRES_DB="$DB" "$IMAGE" >/dev/null         # пароль и база — только для стенда
fi

# 2. Дождаться готовности сервера (до 30 секунд).
for _ in $(seq 1 30); do
    if docker exec "$CONTAINER" pg_isready -U postgres -d "$DB" >/dev/null 2>&1; then
        break                                            # сервер принимает соединения
    fi
    sleep 1                                              # ждём следующую секунду
done

cd "$(dirname "$0")" || exit 1                           # работаем от каталога стенда

# 3. Прогнать файлы по порядку.
for f in sql02-relational-model.sql sql03a-sql-query.sql sql03b-sql-modify.sql sql23-indexes-plan.sql ch26-cache-outbox.sql; do
    out=$(docker exec -i "$CONTAINER" psql -U postgres -d "$DB" \
            -v ON_ERROR_STOP=1 -q -f - < "$f" 2>&1)      # скрипт подаём в psql через stdin
    ok=$(printf '%s\n' "$out" | grep -c 'NOTICE:  ok')    # посчитали успешные проверки
    bad=$(printf '%s\n' "$out" | grep -c 'ПРОВАЛ')        # посчитали провалы
    err=$(printf '%s\n' "$out" | grep -E 'ERROR:' | grep -vc 'ПРОВАЛ')   # ошибки сервера, кроме уже посчитанных провалов
    PASS=$((PASS + ok))                                   # накапливаем итог
    FAIL=$((FAIL + bad + err))                            # провал и ошибка одинаково плохи
    printf '%s: проверок %s, расхождений %s\n' "$f" "$ok" "$((bad + err))"
    if [ "$((bad + err))" -ne 0 ]; then                  # при проблеме показываем подробности
        printf '%s\n' "$out" | grep -E 'NOTICE:  (ok|ПРОВАЛ)|ERROR' | sed 's/^psql:[^:]*:[0-9]*: //'
    fi
done

printf 'Проверок: %d, расхождений: %d\n' "$PASS" "$FAIL"
[ "$FAIL" -eq 0 ]                                        # код возврата: 1 при любом расхождении
