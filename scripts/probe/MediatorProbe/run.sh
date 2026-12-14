#!/usr/bin/env bash
# Стенд главы «Mediator и CQRS»: свой посредник на чистом C#, MediatR (поведения, уведомления, перехват),
# CQRS в одном процессе — запись через EF Core, чтение через Dapper по тому же файлу SQLite.
set -euo pipefail
cd "$(dirname "$0")"

rm -rf bin obj data            # чистая сборка и чистая база каждый прогон
dotnet run                     # 17 проверок; код возврата 1 при расхождении
