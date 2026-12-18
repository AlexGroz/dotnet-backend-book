#!/usr/bin/env bash
# Стенд главы 11 «Выкатка без простоя и миграции данных»: Expand-Contract на SQLite, Blue-Green,
# rolling update с дренажом и readiness, контраст «наивный роутер», сообщение очереди при остановке.
set -euo pipefail
cd "$(dirname "$0")"

rm -rf bin obj                                  # чистая сборка каждый прогон
dotnet restore --source "$HOME/.nuget/packages" -v q >/dev/null   # Microsoft.Data.Sqlite — из локального кеша
dotnet run --no-restore                         # проверки; код возврата 1 при любом расхождении
