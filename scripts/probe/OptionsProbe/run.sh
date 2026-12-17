#!/usr/bin/env bash
# Стенд главы «Options»: IOptions vs IOptionsSnapshot vs IOptionsMonitor, валидация опций.
set -euo pipefail
cd "$(dirname "$0")"

rm -rf bin obj                 # чистая сборка каждый прогон
dotnet run                     # 18 проверок; код возврата 1 при расхождении
