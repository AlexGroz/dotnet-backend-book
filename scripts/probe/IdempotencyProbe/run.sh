#!/usr/bin/env bash
# Стенд главы 5: повторная доставка и способы её пережить.
set -euo pipefail
cd "$(dirname "$0")"

rm -rf data bin obj          # чистая база каждый прогон
dotnet run                   # 5 проверок; код возврата 1 при расхождении
