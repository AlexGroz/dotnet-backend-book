#!/usr/bin/env bash
# Стенд главы 29 «Масштабирование и отказоустойчивость»: ShutdownTimeout против длительности транзакции.
# Поднимает postgres:16 на порту 55434 и запускает стенд (Npgsql 8.0.6 из локального кеша NuGet).
set -uo pipefail

CONTAINER=shutdownprobe-db                       # имя контейнера стенда
PORT=55434                                       # порт на хосте
cd "$(dirname "$0")" || exit 1                   # работаем от каталога стенда

docker rm -f "$CONTAINER" >/dev/null 2>&1        # убрать контейнер прошлого прогона
trap 'docker rm -f "$CONTAINER" >/dev/null 2>&1' EXIT   # уборка при выходе

docker run -d --rm --name "$CONTAINER" -p "$PORT":5432 \
    -e POSTGRES_PASSWORD=secret -e POSTGRES_DB=probe postgres:16 >/dev/null   # сам PostgreSQL

for _ in $(seq 1 30); do                         # ждём готовности сервера (до 30 с)
    docker exec "$CONTAINER" pg_isready -U postgres -d probe >/dev/null 2>&1 && break
    sleep 1
done

rm -rf bin obj                                   # чистая сборка каждый прогон
dotnet restore --source "$HOME/.nuget/packages" -v q >/dev/null   # Npgsql и зависимости — из локального кеша
dotnet run --no-restore -- "Host=localhost;Port=$PORT;Username=postgres;Password=secret;Database=probe"   # проверки стенда
