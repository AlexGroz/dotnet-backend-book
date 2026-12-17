#!/usr/bin/env bash
# Стенд главы «Result»: цена исключения, свой Result<T>, стек, FluentResults, ProblemDetails.
set -euo pipefail
cd "$(dirname "$0")"

rm -rf bin obj                 # чистая сборка каждый прогон
if [ -n "${NUGET_OFFLINE_FEED:-}" ]; then                      # офлайн-режим: пакеты из локального каталога
  dotnet restore --source "$NUGET_OFFLINE_FEED"               # восстанавливаем пакеты без обращения к сети
  dotnet run --no-restore                                     # 22 проверки; код возврата 1 при расхождении
else
  dotnet run                                                  # обычный путь: пакеты из nuget.org
fi
