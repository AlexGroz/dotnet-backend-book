#!/usr/bin/env bash
# Стенд главы «Строитель»: классический Builder с директором, Fluent Builder с дефолтами и валидацией,
# аллокации и время сборки, встроенные Builder'ы .NET (ConfigurationBuilder, WebApplicationBuilder,
# ModelBuilder EF Core), FluentValidation и StringBuilder как «не тот» Builder.
set -euo pipefail
cd "$(dirname "$0")"

rm -rf bin obj            # чистая сборка каждый прогон
dotnet run                # 25 проверок; код возврата 1 при расхождении
