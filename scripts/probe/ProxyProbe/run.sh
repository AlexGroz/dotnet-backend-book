#!/usr/bin/env bash
# Стенд главы «Прокси (Заместитель)»: свои прокси (кэш, защита, ленивый), контраст с декоратором,
# DispatchProxy, Castle DynamicProxy, EF Core Lazy Loading Proxies на SQLite и цена прокси-вызова.
set -euo pipefail
cd "$(dirname "$0")"

rm -rf data bin obj          # чистая база и сборка каждый прогон
mkdir -p data                # папка под SQLite-файл
dotnet run                   # 27 проверок; код возврата 1 при расхождении
