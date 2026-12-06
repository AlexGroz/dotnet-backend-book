#!/usr/bin/env bash
# Стенд трёхброкерного кластера Kafka для глав 1–6 раздела Kafka.
# Показывает то, чего не видно на одном брокере: лидер партиции, распределение реплик, ISR.
# Запуск: scripts/probe/kafka/run.sh   (нужен только docker + docker compose)

set -uo pipefail                                            # без -e: шаги идут последовательно
cd "$(dirname "$0")" || exit 1                              # работаем от каталога стенда
COMPOSE=docker-compose.yml                                  # файл кластера из трёх брокеров
K=/opt/kafka/bin                                            # каталог утилит внутри контейнера
BOOT=kafka1:9092                                            # INTERNAL-адрес: утилиты ходят изнутри сети
ORDERS="Topic: orders"                                      # фильтр: только топик orders, без служебных

describe() {                                                # показать партиции топика orders
    docker exec kafka1 "$K/kafka-topics.sh" --bootstrap-server "$BOOT" --describe --topic orders \
        | grep -E "Topic: orders|Partition:"                # заголовок и строки партиций
}

echo "== 1. Кластер: три брокера, один лидер кворума =="
docker compose -f "$COMPOSE" up -d                          # поднять три брокера (идемпотентно)
for _ in $(seq 1 40); do                                    # ждём готовности до 80 секунд
    if docker exec kafka1 "$K/kafka-topics.sh" --bootstrap-server "$BOOT" --list >/dev/null 2>&1; then
        break                                               # брокер ответил — двигаемся дальше
    fi
    sleep 2                                                 # пауза между попытками
done
docker exec kafka1 "$K/kafka-metadata-quorum.sh" --bootstrap-server "$BOOT" describe --status 2>/dev/null \
    | grep -E 'ClusterId|LeaderId|CurrentVoters'            # состав кворума и кто им управляет
docker exec kafka1 "$K/kafka-broker-api-versions.sh" --bootstrap-server "$BOOT" 2>/dev/null \
    | grep -oE '^kafka[0-9]+:[0-9]+' | sort -u              # какие брокеры отвечают клиенту

echo
echo "== 2. Топик на 3 партиции и 3 реплики =="
docker exec kafka1 "$K/kafka-topics.sh" --bootstrap-server "$BOOT" --delete --topic orders >/dev/null 2>&1   # чистим прошлый прогон
sleep 3                                                                   # удаление асинхронное
docker exec kafka1 "$K/kafka-topics.sh" --bootstrap-server "$BOOT" \
    --create --topic orders --partitions 3 --replication-factor 3         # три партиции, у каждой три копии
sleep 3                                                                   # даём метаданным разойтись
describe                                                                  # таблица лидеров, реплик и ISR

echo
echo "== 3. Ключ решает партицию: видно, где легло каждое сообщение =="
printf 'k1:a\nk2:b\nk3:c\nk4:d\nk5:e\nk6:f\n' | docker exec -i kafka1 "$K/kafka-console-producer.sh" \
    --bootstrap-server "$BOOT" --topic orders --property parse.key=true --property key.separator=:   # шесть сообщений с ключами
docker exec kafka1 "$K/kafka-console-consumer.sh" --bootstrap-server "$BOOT" --topic orders --from-beginning \
    --property print.key=true --property print.partition=true --timeout-ms 4000 2>/dev/null   # ключ + номер партиции
docker exec kafka1 "$K/kafka-get-offsets.sh" --bootstrap-server "$BOOT" --topic orders    # сколько записей в каждой партиции

echo
echo "== 4. Отказ брокера с лидером партиции =="
LEADER=$(docker exec kafka1 "$K/kafka-topics.sh" --bootstrap-server "$BOOT" --describe --topic orders \
    | awk '/Partition: 2/ {for (i=1;i<=NF;i++) if ($i=="Leader:") print $(i+1)}')   # кто лидер партиции 2
echo "останавливаем брокера $LEADER"                          # говорим, кого именно гасим
docker stop "kafka$LEADER" >/dev/null                        # имитируем отказ
sleep 15                                                     # ждём выборов нового лидера
describe                                                     # лидер сменился, ISR сузился до двух
docker exec kafka1 "$K/kafka-topics.sh" --bootstrap-server "$BOOT" --describe --under-replicated-partitions 2>/dev/null \
    | grep -c "$ORDERS" | sed 's/^/недокопированных партиций orders: /'   # сколько партиций без полного набора
printf 'k7:g\n' | docker exec -i kafka1 "$K/kafka-console-producer.sh" --bootstrap-server "$BOOT" --topic orders \
    --property parse.key=true --property key.separator=: >/dev/null 2>&1   # запись продолжает работать
docker exec kafka1 "$K/kafka-get-offsets.sh" --bootstrap-server "$BOOT" --topic orders    # k7 добавился одной партиции

echo
echo "== 5. Брокер вернулся: ISR восстанавливается =="
docker start "kafka$LEADER" >/dev/null                       # поднимаем брокера обратно
for _ in $(seq 1 30); do                                     # ждём догона до 60 секунд
    FULL=$(docker exec kafka1 "$K/kafka-topics.sh" --bootstrap-server "$BOOT" --describe --topic orders \
        | grep -cE 'Isr: [0-9]+, [0-9]+, [0-9]+')            # партиции с тремя живыми репликами
    [ "$FULL" -ge 3 ] && break                               # все три партиции снова в полном ISR
    sleep 2                                                  # пауза между проверками
done
describe                                                     # ISR снова из трёх брокеров
docker exec kafka1 "$K/kafka-topics.sh" --bootstrap-server "$BOOT" --describe --under-replicated-partitions 2>/dev/null \
    | grep -c "$ORDERS" | sed 's/^/недокопированных партиций orders: /'   # ноль — реплики догнали
