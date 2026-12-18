#!/usr/bin/env bash
# Стенд главы 12 «Безопасность: токены доступа и контекст пользователя»: шлюз, orders, billing,
# проброс токена, token exchange, скоупы (401 против 403) и подделанный заголовок.
set -euo pipefail
cd "$(dirname "$0")"

rm -rf bin obj                                  # чистая сборка каждый прогон
dotnet restore --source "$HOME/.nuget/packages" -v q >/dev/null   # JwtBearer и IdentityModel — из локального кеша
dotnet run --no-restore                         # проверки; код возврата 1 при любом расхождении
