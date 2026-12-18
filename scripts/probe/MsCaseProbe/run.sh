#!/usr/bin/env bash
# Стенд главы 15 «Сквозной разбор и вопросы на интервью»:
# цепочка шлюз → orders → inventory + payments, закон Литтла, ретраи и доступность, очередь при перегрузке.
set -euo pipefail
cd "$(dirname "$0")"

rm -rf bin obj                                                        # чистая сборка каждый прогон
dotnet restore MsCaseProbe.csproj --source "$HOME/.nuget/packages" -v q >/dev/null   # NuGet-пакетов нет, restore офлайн
dotnet run --no-restore --project MsCaseProbe.csproj                  # проверки; код возврата 1 при любом расхождении
