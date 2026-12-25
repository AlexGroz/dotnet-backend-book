#!/usr/bin/env bash
# Стенд главы kf08 (KafkaFlow): KafkaFlow поверх Kafka 3.9.1 — DI, типизированный обработчик, повторы.
# Запуск: scripts/probe/KafkaFlowProbe/run.sh   (нужен только docker + dotnet)

set -uo pipefail                                        # без -e: шаги идут последовательно
PROBE="$(cd "$(dirname "$0")" && pwd)"                  # абсолютный путь к проекту KafkaFlowProbe
STAND="$(cd "$PROBE/../kafka-outbox" && pwd)"           # тот же стенд, что у KafkaOutboxProbe
cd "$STAND" || exit 1                                   # работаем от каталога стенда

docker compose -f docker-compose.yml up -d              # поднять kafka-outbox и pg-outbox
for _ in $(seq 1 40); do                                # ждём брокер Kafka
    if docker exec kafka-outbox /opt/kafka/bin/kafka-topics.sh --bootstrap-server localhost:29093 --list >/dev/null 2>&1; then break; fi
    sleep 2                                             # пауза между попытками
done

# чистый топик и группа: KafkaFlow пересоздаст топик сам (CreateTopicIfNotExists)
docker exec kafka-outbox /opt/kafka/bin/kafka-topics.sh --bootstrap-server localhost:29093 --delete --topic orders.flow >/dev/null 2>&1
sleep 1                                                 # удаление топика асинхронное
docker exec kafka-outbox /opt/kafka/bin/kafka-consumer-groups.sh --bootstrap-server localhost:29093 --delete --group flow-workers >/dev/null 2>&1

echo "== KafkaFlow: hosted service, продюсер, обработчик с повтором =="
dotnet run --project "$PROBE" | grep -E 'Partitions assigned|publish:|handler:|RetrySimpleMiddleware|Offsets committed'

echo "== топик orders.flow =="
docker exec kafka-outbox /opt/kafka/bin/kafka-topics.sh --bootstrap-server localhost:29093 --describe --topic orders.flow | grep -E 'Topic:|Partition:' | cut -c1-140
