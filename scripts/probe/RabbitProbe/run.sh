#!/usr/bin/env bash
# Стенд главы mq07 «Диагностика аварий и эксплуатация»: shovel, зависший потребитель, утечка каналов.
# Запуск: scripts/probe/RabbitProbe/run.sh   (нужен только docker + dotnet)
# Контейнеры: rmq (RabbitMQ 3.13.7 management, 5672/15672) и pg (PostgreSQL 16, 5432) из rabbit/docker-compose.yml.

set -uo pipefail                                        # без -e: опыты идут последовательно
PROBE="$(cd "$(dirname "$0")" && pwd)"                  # абсолютный путь к проекту RabbitProbe
STAND="$(cd "$PROBE/../rabbit" && pwd)"                 # абсолютный путь к docker-compose.yml стенда
cd "$STAND" || exit 1                                   # работаем от каталога стенда

docker compose -f docker-compose.yml up -d              # поднять rmq и pg
docker start rmq >/dev/null 2>&1                        # обход гонки первого старта с .erlang.cookie
for _ in $(seq 1 50); do                                # ждём, пока приложение брокера поднимется
    if docker exec rmq rabbitmqctl status >/dev/null 2>&1; then break; fi  # приложение ответило — готов
    sleep 2                                             # пауза между попытками
done
docker exec rmq rabbitmq-plugins enable rabbitmq_shovel >/dev/null 2>&1   # встроенный плагин shovel

echo "== 1. Shovel: возвращаем сообщения из q.dead в q.work =="
dotnet run --project "$PROBE" -- shovel-seed            # кладём 5 сообщений в q.dead
echo "-- до shovel --"
docker exec rmq rabbitmqctl list_queues -p / name messages 2>/dev/null | grep -E 'q\.|name'
docker exec rmq rabbitmqctl set_parameter shovel shovel-back \
  '{"src-uri":"amqp://","src-queue":"q.dead","dest-uri":"amqp://","dest-queue":"q.work","ack-mode":"on-confirm"}' >/dev/null
sleep 4                                                 # дать shovel переложить сообщения
echo "-- после shovel --"
docker exec rmq rabbitmqctl list_queues -p / name messages 2>/dev/null | grep -E 'q\.|name'
dotnet run --project "$PROBE" -- drain-work             # читаем q.work: что именно вернулось
docker exec rmq rabbitmqctl clear_parameter shovel shovel-back >/dev/null  # убираем динамический shovel

echo "== 2. Зависший потребитель: prefetch 10, ack не приходит =="
dotnet run --project "$PROBE" -- stuck > /tmp/mq_stuck.log 2>&1 &   # держит 10 неподтверждённых
STUCK_PID=$!                                            # pid фонового опыта
sleep 4                                                 # ждём, пока потребитель наберёт окно
echo "-- list_queues --"
docker exec rmq rabbitmqctl list_queues -p / name messages_ready messages_unacknowledged consumers 2>/dev/null \
    | grep -E 'q\.|name'                                # ready=2, unacknowledged=10, consumers=1
echo "-- list_consumers --"
docker exec rmq rabbitmqctl list_consumers -p / 2>/dev/null   # prefetch_count=10, ack_required=true
echo "-- list_channels --"
docker exec rmq rabbitmqctl list_channels -p / consumer_count messages_unacknowledged prefetch_count 2>/dev/null
wait "$STUCK_PID"                                       # дожидаемся конца опыта
tail -n 2 /tmp/mq_stuck.log                             # «итог получено=10, подтверждено=0»

echo "== 3. Утечка каналов: 300 каналов без закрытия =="
dotnet run --project "$PROBE" -- leak > /tmp/mq_leak.log 2>&1 &     # создаёт каналы и держит соединение
LEAK_PID=$!                                             # pid фонового опыта
sleep 5                                                 # даём каналам появиться
echo "-- каналов при утечке --"
docker exec rmq rabbitmqctl list_channels -p / -q 2>/dev/null | grep -c rabbit@   # строк = каналов
wait "$LEAK_PID"                                        # соединение закрылось
sleep 2                                                 # брокер успел убрать каналы
echo "-- каналов после обрыва соединения --"
docker exec rmq rabbitmqctl list_channels -p / -q 2>/dev/null | grep -c rabbit@

echo "== 3b. То же, но канал на операцию закрывается =="
dotnet run --project "$PROBE" -- leak-fixed > /tmp/mq_leakfixed.log 2>&1 &  # await using на каждой операции
FIXED_PID=$!                                            # pid фонового опыта
sleep 5                                                 # 300 операций уже прошли
docker exec rmq rabbitmqctl list_channels -p / -q 2>/dev/null | grep -c rabbit@      # сколько каналов осталось
wait "$FIXED_PID"                                       # дожидаемся конца опыта
rm -f /tmp/mq_stuck.log /tmp/mq_leak.log /tmp/mq_leakfixed.log   # убираем временные логи
