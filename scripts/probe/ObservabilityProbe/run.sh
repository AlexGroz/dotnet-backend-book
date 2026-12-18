#!/usr/bin/env bash
# Стенд главы 10 «Наблюдаемость распределённой системы»: три сервиса в одном процессе (gateway → orders → billing),
# W3C traceparent, OpenTelemetry SDK, логи с trace-id, метрики и health-проверки readiness.
set -euo pipefail
cd "$(dirname "$0")"

rm -rf bin obj                                  # чистая сборка каждый прогон
dotnet restore --source "$HOME/.nuget/packages" -v q >/dev/null   # пакеты OpenTelemetry — из локального кеша
dotnet run --no-restore                         # проверки; код возврата 1 при любом расхождении
