#!/usr/bin/env bash
# Стенд главы kf07: Kafka 3.9.1 + Confluent Schema Registry 7.9.0 — JSON Schema, wire-формат, BACKWARD.
# Запуск: scripts/probe/SchemaRegistryProbe/run.sh   (нужен только docker + dotnet)

set -uo pipefail                                        # без -e: опыты идут последовательно
PROBE="$(cd "$(dirname "$0")" && pwd)"                  # абсолютный путь к проекту SchemaRegistryProbe
STAND="$(cd "$PROBE/../schema-registry" && pwd)"        # абсолютный путь к docker-compose.yml стенда
cd "$STAND" || exit 1                                   # работаем от каталога стенда

docker compose -f docker-compose.yml up -d              # поднять kafka-sr и schema-registry
for _ in $(seq 1 40); do                                # ждём брокер Kafka
    if docker exec kafka-sr /opt/kafka/bin/kafka-topics.sh --bootstrap-server localhost:29092 --list >/dev/null 2>&1; then break; fi
    sleep 2                                             # пауза между попытками
done
for _ in $(seq 1 60); do                                # ждём HTTP API Schema Registry
    if curl -sf http://localhost:8081/subjects >/dev/null 2>&1; then break; fi
    sleep 2                                             # пауза между попытками
done

# чистый топик, чистые subject'ы и группы — чтобы прогон повторялся с теми же цифрами
docker exec kafka-sr /opt/kafka/bin/kafka-topics.sh --bootstrap-server localhost:29092 --delete --topic orders >/dev/null 2>&1
sleep 1                                                 # удаление топика асинхронное
docker exec kafka-sr /opt/kafka/bin/kafka-topics.sh --bootstrap-server localhost:29092 --create --topic orders --partitions 3 --replication-factor 1 >/dev/null 2>&1
curl -s -X DELETE "http://localhost:8081/subjects/orders-value" >/dev/null 2>&1             # стереть schema subject (мягко)
curl -s -X DELETE "http://localhost:8081/subjects/orders-value?permanent=true" >/dev/null 2>&1  # и окончательно
for g in sr-demo sr-demo-v2 sr-raw; do                  # оффсеты демо-групп
    docker exec kafka-sr /opt/kafka/bin/kafka-consumer-groups.sh --bootstrap-server localhost:29092 --delete --group "$g" >/dev/null 2>&1
done

echo "== 1. Продюсер: схема из типа и авторегистрация =="
dotnet run --project "$PROBE" -- produce                # schema id, subjects, compatibility

echo "== HTTP API реестра =="
echo -n "subjects: "; curl -s http://localhost:8081/subjects; echo
echo -n "versions: "; curl -s http://localhost:8081/subjects/orders-value/versions; echo
echo -n "config (глобальный): "; curl -s http://localhost:8081/config; echo
echo -n "config (subject):    "; curl -s http://localhost:8081/config/orders-value; echo

echo "== 2. Потребитель читает по контракту V1 =="
dotnet run --project "$PROBE" -- consume                # десериализация по id схемы из заголовка

echo "== 3. Байты сообщения: magic byte + 4 байта schema id =="
dotnet run --project "$PROBE" -- raw                    # 00 00 00 00 01 и JSON после заголовка

echo "== 4. Совместимая эволюция: добавлено необязательное поле note =="
dotnet run --project "$PROBE" -- evolve                 # версии 1 и 2, V2 читает старые сообщения
echo -n "versions: "; curl -s http://localhost:8081/subjects/orders-value/versions; echo

echo "== 5. Ломающая эволюция: удалён обязательный amount =="
dotnet run --project "$PROBE" -- break                  # реестр отвечает 409, версии не изменились
echo -n "versions: "; curl -s http://localhost:8081/subjects/orders-value/versions; echo
