#!/usr/bin/env bash
# Стенд главы 25: конкурентный доступ в EF Core — токен версии против «пессимистичной» блокировки.
set -euo pipefail
cd "$(dirname "$0")"

rm -rf data bin obj          # чистая база и сборка каждый прогон
mkdir -p data                # папка под SQLite-файл
dotnet run                   # 10 проверок; код возврата 1 при расхождении
