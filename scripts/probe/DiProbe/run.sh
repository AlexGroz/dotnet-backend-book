#!/usr/bin/env bash
# Стенд главы «Dependency Injection»: времена жизни, captive dependency, Scrutor и Autofac.
set -euo pipefail
cd "$(dirname "$0")"

rm -rf bin obj                 # чистая сборка каждый прогон
dotnet run                     # 33 проверки; код возврата 1 при расхождении
