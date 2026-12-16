#!/usr/bin/env bash
# Стенд главы 7: репозиторий и Unit of Work — что делает спецификация поверх EF Core и что остаётся у DbContext.
set -euo pipefail
cd "$(dirname "$0")"

rm -rf data bin obj          # чистая база и сборка каждый прогон
mkdir -p data                # папка под SQLite-файл
dotnet run                   # 14 проверок; код возврата 1 при расхождении
