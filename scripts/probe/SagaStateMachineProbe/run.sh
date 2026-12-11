#!/usr/bin/env bash
# Стенд главы 38 (часть 2): сага как конечный автомат на MassTransit + EF, состояние в базе.
set -euo pipefail
cd "$(dirname "$0")"

rm -rf data bin obj          # чистая база и сборка каждый прогон
mkdir -p data                # папка под SQLite-файл
dotnet run                   # 4 проверки; код возврата 1 при расхождении