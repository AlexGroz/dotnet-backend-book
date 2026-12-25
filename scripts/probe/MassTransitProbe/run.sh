#!/usr/bin/env bash
# Стенд главы mq09 «MassTransit поверх RabbitMQ»: топология, UseMessageRetry, очередь *_error и MT-Fault-*.
# Запуск: scripts/probe/MassTransitProbe/run.sh   (нужен только docker + dotnet)
# Контейнер: rmq (RabbitMQ 3.13.7 management, 5672/15672) из rabbit/docker-compose.yml.

set -uo pipefail                                        # без -e: опыты идут последовательно
PROBE="$(cd "$(dirname "$0")" && pwd)"                  # абсолютный путь к проекту MassTransitProbe
STAND="$(cd "$PROBE/../rabbit" && pwd)"                 # абсолютный путь к docker-compose.yml стенда
cd "$STAND" || exit 1                                   # работаем от каталога стенда

docker compose -f docker-compose.yml up -d              # поднять rmq (и pg — он нужен mq08)
docker start rmq >/dev/null 2>&1                        # обход гонки первого старта с .erlang.cookie
for _ in $(seq 1 50); do                                # ждём, пока приложение брокера поднимется
    if docker exec rmq rabbitmqctl status >/dev/null 2>&1; then break; fi  # готов
    sleep 2                                             # пауза между попытками
done

reset_broker() {                                        # пустой брокер перед каждым опытом
    docker exec rmq rabbitmqctl stop_app >/dev/null 2>&1   # остановить приложение
    docker exec rmq rabbitmqctl reset >/dev/null 2>&1      # стереть очереди, обменники и привязки
    docker exec rmq rabbitmqctl start_app >/dev/null 2>&1  # поднять заново
    sleep 2                                             # дать брокеру ожить
}

echo "== 1. Встроенный EF Outbox: регистрация без брокера =="
dotnet run --project "$PROBE" -- outbox-config          # конфигурация из главы, без запуска хоста

reset_broker
echo "== 2. Публикация и обработка: топология, которую MassTransit создал сам =="
dotnet run --project "$PROBE" -- pubsub > /tmp/mt_pubsub.log 2>&1   # publish + consumer
grep -E 'Configured endpoint|Bus started|publish:|consumer:' /tmp/mt_pubsub.log
echo "-- list_exchanges --"
docker exec rmq rabbitmqctl list_exchanges -p / name type 2>/dev/null | grep -vE '^amq\.|^Listing|^name'
echo "-- list_queues --"
docker exec rmq rabbitmqctl list_queues -p / name durable messages 2>/dev/null | grep -vE '^Timeout|^Listing|^name'
echo "-- list_bindings --"
docker exec rmq rabbitmqctl list_bindings -p / 2>/dev/null | grep -E 'Order|source_name' | cut -c1-160

reset_broker
echo "== 3. Падающий консьюмер: UseMessageRetry и очередь Failing_error =="
dotnet run --project "$PROBE" -- failing > /tmp/mt_failing.log 2>&1  # три попытки и error
grep -E 'publish:|failing-consumer:' /tmp/mt_failing.log
echo "-- list_queues --"
docker exec rmq rabbitmqctl list_queues -p / name durable messages 2>/dev/null | grep -vE '^Timeout|^Listing|^name'
echo "-- list_exchanges --"
docker exec rmq rabbitmqctl list_exchanges -p / name type 2>/dev/null | grep -vE '^amq\.|^Listing|^name'

echo "== 4. Заголовки MT-Fault-* в очереди Failing_error =="
dotnet run --project "$PROBE" -- faultread Failing_error    # читаем одно сообщение и печатаем заголовки
rm -f /tmp/mt_pubsub.log /tmp/mt_failing.log            # временные логи убраны
