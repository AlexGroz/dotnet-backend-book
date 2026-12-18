#!/usr/bin/env bash
# Стенд главы 13 «Тестирование микросервисов: компонентные тесты»:
# WebApplicationFactory поднимает сервис в памяти, Testcontainers — PostgreSQL 16 и RabbitMQ в Docker.
set -uo pipefail
cd "$(dirname "$0")" || exit 1

FEED="$(cd ../.. && mkdir -p .cache/feed && cd .cache/feed && pwd)"    # scripts/.cache/feed (в .gitignore)
python3 ensure-feed.py Microsoft.AspNetCore.Mvc.Testing=8.0.11 \
    Testcontainers.PostgreSql=3.10.0 Testcontainers.RabbitMq=3.10.0 \
    Npgsql=8.0.6 RabbitMQ.Client=7.2.2 \
    || { echo "не удалось скачать пакеты в $FEED"; exit 1; }            # нужны Mvc.Testing и Testcontainers

ids=$(docker ps -aq --filter label=org.testcontainers=true)            # контейнеры прошлых прогонов
[ -n "$ids" ] && docker rm -f $ids >/dev/null 2>&1                     # убрать, чтобы не копить образы и порты

rm -rf ComponentTestProbe/bin ComponentTestProbe/obj Service/bin Service/obj   # чистая сборка

dotnet restore ComponentTestProbe/ComponentTestProbe.csproj \
    --source "$HOME/.nuget/packages" --source "$FEED" -v q >/dev/null  # офлайн-источники: кеш и собранный фид

log=$(mktemp)                                                          # вывод стенда — во временный файл
dotnet run --no-restore --project ComponentTestProbe/ComponentTestProbe.csproj > "$log" 2>&1
code=$?                                                                # код возврата стенда
grep -vE '^\[testcontainers' "$log"                                    # без технического лога Testcontainers
rm -f "$log"                                                           # временный файл больше не нужен
exit $code                                                             # код возврата: 1 при расхождении
