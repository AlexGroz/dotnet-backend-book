#!/usr/bin/env bash
# Стенд главы 7: потеря события без outbox, доставка после сбоя, отсутствие дублей, откат.
set -euo pipefail
cd "$(dirname "$0")"

rm -rf data bin obj          # чистая база каждый прогон
dotnet run                   # 5 проверок; код возврата 1 при расхождении
