#!/usr/bin/env bash
# Стенд главы «Наблюдатель»: event и подписки в C#, список обработчиков из DI, MediatR INotification
# и главная ловушка — публикация события до SaveChanges.
set -euo pipefail
cd "$(dirname "$0")"

rm -rf bin obj data            # чистая сборка и чистая база каждый прогон
dotnet run                     # 13 проверок; код возврата 1 при расхождении
