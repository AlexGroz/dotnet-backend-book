#!/usr/bin/env bash
# Стенд главы mq08 «Надёжная интеграция с БД: Transactional Outbox и идемпотентность».
# Запуск: scripts/probe/OutboxMqProbe/run.sh   (нужен только docker + dotnet)
# Контейнеры: pg (PostgreSQL 16, 5432) и rmq (RabbitMQ 3.13.7, 5672) из rabbit/docker-compose.yml.

set -uo pipefail                                        # без -e: шаги идут последовательно
PROBE="$(cd "$(dirname "$0")" && pwd)"                  # абсолютный путь к проекту OutboxMqProbe
STAND="$(cd "$PROBE/../rabbit" && pwd)"                 # абсолютный путь к docker-compose.yml стенда
cd "$STAND" || exit 1                                   # работаем от каталога стенда

docker compose -f docker-compose.yml up -d              # поднять pg и rmq
docker start rmq >/dev/null 2>&1                        # обход гонки первого старта с .erlang.cookie
for _ in $(seq 1 50); do                                # ждём брокер
    if docker exec rmq rabbitmqctl status >/dev/null 2>&1; then break; fi  # приложение ответило
    sleep 2                                             # пауза между попытками
done
for _ in $(seq 1 30); do                                # ждём PostgreSQL
    if docker exec pg pg_isready -U postgres >/dev/null 2>&1; then break; fi  # база готова
    sleep 1                                             # пауза между попытками
done

echo "== 1. Заказ и строка outbox — одной транзакцией =="
dotnet run --project "$PROBE" -- enqueue                # INSERT orders + INSERT outbox, COMMIT

echo "== 2. Воркер: SELECT … FOR UPDATE SKIP LOCKED, publish с confirm, sent_at =="
dotnet run --project "$PROBE" -- worker                 # публикует пачку и проставляет sent_at

echo "== 3. Потребитель: processed_messages + эффект в одной транзакции =="
dotnet run --project "$PROBE" -- consume                # applied=1

echo "== 4. Повторная доставка того же MessageId =="
dotnet run --project "$PROBE" -- redeliver              # публикуем то же сообщение ещё раз
dotnet run --project "$PROBE" -- consume                # duplicate=1, эффект не применяется

echo "== 5. Итог =="
dotnet run --project "$PROBE" -- summary                # orders=1, shipments=1, processed=1, unsent=0
