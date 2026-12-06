#!/usr/bin/env bash
# Стенд главы 24 (ADO.NET и пул соединений): Ловушка 2 TransactionScope.
# Поднимает ДВА сервера postgres:16 (имена server1 и server2 в docker-сети) и прогоняет
# проверку внутри контейнера .NET — чтобы строки подключения в главе были буквально Host=server1.
# Запуск: scripts/probe/TxScopeProbe/run.sh   (нужен только docker)

set -uo pipefail                                          # без -e: сначала убираем за собой, потом отдаём код
NET=txprobe                                              # docker-сеть стенда
DB1=txprobe-server1                                      # контейнер первого сервера
DB2=txprobe-server2                                      # контейнер второго сервера
APP=txprobe-app                                          # контейнер с самим стендом
IMAGE_DB=postgres:16                                     # образ сервера (тот же, что в SQL-главах)
IMAGE_APP=mcr.microsoft.com/dotnet/aspnet:8.0-alpine     # рантайм .NET 8 для запуска проверки

# 0. Убрать остатки прошлого запуска, чтобы прогон был идемпотентным.
docker rm -f "$DB1" "$DB2" "$APP" >/dev/null 2>&1        # контейнеры (если были)
docker network rm "$NET" >/dev/null 2>&1                 # сеть (если была)

# 1. Сеть стенда: в ней серверы получают имена server1 и server2.
docker network create "$NET" >/dev/null                  # своя сеть — свои имена

# 2. Два независимых сервера. Network-alias задаёт то имя, которое увидит клиент.
docker run -d --rm --name "$DB1" --network "$NET" --network-alias server1 \
    -e POSTGRES_PASSWORD=secret -e POSTGRES_DB=app "$IMAGE_DB" >/dev/null   # сервер 1
docker run -d --rm --name "$DB2" --network "$NET" --network-alias server2 \
    -e POSTGRES_PASSWORD=secret -e POSTGRES_DB=app "$IMAGE_DB" >/dev/null   # сервер 2

# 3. Дождаться готовности обоих (до 60 секунд: два сервера стартуют дольше одного).
for _ in $(seq 1 60); do
    ready=1                                              # считаем, что оба готовы...
    for c in "$DB1" "$DB2"; do                           # ...и проверяем каждый
        docker exec "$c" pg_isready -U postgres -d app >/dev/null 2>&1 || ready=0  # этот ещё не готов
    done
    [ "$ready" -eq 1 ] && break                          # оба отвечают — можно работать
    sleep 1                                              # ждём следующую секунду
done

# 4. Собрать стенд на хосте (пакеты берутся из локального кэша NuGet).
cd "$(dirname "$0")" || exit 1                           # работаем от каталога стенда: publish рядом с проектом
dotnet publish -c Release -v quiet -o ./publish >/dev/null || { echo "сборка не удалась"; docker rm -f "$DB1" "$DB2" >/dev/null; docker network rm "$NET" >/dev/null; exit 1; }

# 5. Прогнать проверку внутри сети стенда: там видны имена server1 и server2.
docker run --rm --name "$APP" --network "$NET" \
    -v "$PWD/publish:/app" -w /app "$IMAGE_APP" dotnet TxScopeProbe.dll   # код возврата — код стенда
RC=$?                                                                     # запомнили результат прогона

# 6. Убрать за собой: контейнеры уже с --rm, осталось погасить сеть.
docker rm -f "$DB1" "$DB2" >/dev/null 2>&1                               # серверы останавливаем сразу
docker network rm "$NET" >/dev/null 2>&1                                 # сеть удаляем
exit "$RC"                                                               # 1 при любом расхождении
