#!/usr/bin/env bash
# Стенд Redis-глав rd07 (Redlock) и rd08 (пайплайны, транзакции, Pub/Sub).
# Запуск: scripts/probe/RedisProbe/run.sh   (нужен только docker + dotnet)
# Контейнеры: rds (6379) — глава 8; rl1, rl2, rl3 (7010–7012) — кворум Redlock из главы 7.

set -uo pipefail                                        # без -e: опыты идут последовательно
PROBE="$(cd "$(dirname "$0")" && pwd)"                  # абсолютный путь к проекту RedisProbe
STAND="$(cd "$PROBE/../redis" && pwd)"                  # абсолютный путь к docker-compose.yml стенда
cd "$STAND" || exit 1                                   # работаем от каталога стенда

docker compose -f docker-compose.yml up -d              # поднять rds, rl1, rl2, rl3
for _ in $(seq 1 40); do                                # ждём готовности основного Redis до 40 с
    if docker exec rds redis-cli ping >/dev/null 2>&1; then break; fi   # ответил — идём дальше
    sleep 1                                             # пауза между попытками
done
echo "== пайплайны: 500 последовательно против пачки =="
dotnet run --project "$PROBE" -- pipelines               # замер пачки и последовательного цикла

echo "== транзакции: WATCH-условие и ошибка внутри MULTI =="
dotnet run --project "$PROBE" -- tx                     # CreateTransaction + Condition.StringEqual

echo "== MULTI/EXEC глазами redis-cli =="
printf 'MULTI\nSET tx:raw abc\nINCR tx:raw\nSET tx:raw2 yes\nEXEC\nGET tx:raw\nGET tx:raw2\n' \
    | docker exec -i rds redis-cli                       # сырой протокол транзакции с ошибкой внутри

echo "== списки: LPUSH/RPUSH одним значением и массивом (глава 4) =="
dotnet run --project "$PROBE" -- lists                   # порядок элементов при LPUSH пачкой

echo "== множества: SADD одним элементом (bool) и массивом (long) (глава 4) =="
dotnet run --project "$PROBE" -- sets                    # True/False и сколько добавилось

echo "== двухуровневый кэш: L1 MemoryCache + L2 Redis + Pub/Sub =="
dotnet run --project "$PROBE" -- pubsub                 # инвалидация L1 на всех репликах

echo "== RedLock.net: кворум из трёх узлов и продление лока =="
dotnet run --project "$PROBE" -- redlock                # CreateLockAsync, watchdog, освобождение
docker exec rl1 redis-cli KEYS 'redlock:*'              # ключей лока после Dispose не осталось
