#!/usr/bin/env bash
# Стенд главы kf08 (Transactional Outbox): PostgreSQL 16 + Kafka 3.9.1, воркер и потребитель.
# Запуск: scripts/probe/KafkaOutboxProbe/run.sh   (нужен только docker + dotnet)

set -uo pipefail                                        # без -e: шаги идут последовательно
PROBE="$(cd "$(dirname "$0")" && pwd)"                  # абсолютный путь к проекту KafkaOutboxProbe
STAND="$(cd "$PROBE/../kafka-outbox" && pwd)"           # абсолютный путь к docker-compose.yml стенда
cd "$STAND" || exit 1                                   # работаем от каталога стенда

docker compose -f docker-compose.yml up -d              # поднять kafka-outbox и pg-outbox
for _ in $(seq 1 40); do                                # ждём брокер Kafka
    if docker exec kafka-outbox /opt/kafka/bin/kafka-topics.sh --bootstrap-server localhost:29093 --list >/dev/null 2>&1; then break; fi
    sleep 2                                             # пауза между попытками
done
for _ in $(seq 1 30); do                                # ждём PostgreSQL
    if docker exec pg-outbox pg_isready -U postgres >/dev/null 2>&1; then break; fi
    sleep 1                                             # пауза между попытками
done

# чистый топик и чистые оффсеты группы — чтобы прогон повторялся с теми же цифрами
docker exec kafka-outbox /opt/kafka/bin/kafka-topics.sh --bootstrap-server localhost:29093 --delete --topic orders.events >/dev/null 2>&1
sleep 1                                                 # удаление топика асинхронное
docker exec kafka-outbox /opt/kafka/bin/kafka-topics.sh --bootstrap-server localhost:29093 --create --topic orders.events --partitions 3 --replication-factor 1 >/dev/null 2>&1
docker exec kafka-outbox /opt/kafka/bin/kafka-consumer-groups.sh --bootstrap-server localhost:29093 --delete --group outbox-demo >/dev/null 2>&1

echo "== 1. Заказы и события outbox — одной транзакцией БД =="
dotnet run --project "$PROBE" -- enqueue                # orders=2, outbox=3

echo "== 2. Воркер: SELECT … FOR UPDATE SKIP LOCKED, ключ = AggregateId =="
dotnet run --project "$PROBE" -- worker                 # ключ order-1 → одна партиция, порядок сохранён

echo "== 3. Потребитель: ключи, партиции и оффсеты =="
dotnet run --project "$PROBE" -- consume                # order-1: offset 0 и 1 в одной партиции

echo "== outbox после прогона =="
docker exec pg-outbox psql -U postgres -d shop -c "SELECT id, aggregate_id, sent_at IS NOT NULL AS sent FROM outbox ORDER BY id;"
