#!/usr/bin/env bash
# Стенд главы 3: синхронный вызов против асинхронного (задержки, всплеск, ack).
set -euo pipefail
cd "$(dirname "$0")"

rm -rf bin obj          # чистая сборка
dotnet run              # 7 проверок; код возврата 1 при расхождении
