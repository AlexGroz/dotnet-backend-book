#!/usr/bin/env bash
# Стенд главы 14 «Шасси микросервиса и внешняя конфигурация»:
# общая библиотека Chassis (health, трассировка, ретраи) в двух сервисах + порядок источников конфигурации.
set -euo pipefail
cd "$(dirname "$0")"

rm -rf ChassisProbe/bin ChassisProbe/obj Chassis/bin Chassis/obj   # чистая сборка каждый прогон
dotnet restore ChassisProbe/ChassisProbe.csproj \
    --source "$HOME/.nuget/packages" -v q >/dev/null                # пакеты OpenTelemetry и Http.Resilience — из локального кеша
dotnet run --no-restore --project ChassisProbe/ChassisProbe.csproj  # проверки; код возврата 1 при любом расхождении
