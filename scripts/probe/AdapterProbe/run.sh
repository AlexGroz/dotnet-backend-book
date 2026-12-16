#!/usr/bin/env bash
# Стенд главы «Адаптер»: перевод чужого SDK в наш порт, композиция против наследования,
# DI с декоратором поверх адаптера и потоковый адаптер IEnumerable → IAsyncEnumerable.
set -euo pipefail
cd "$(dirname "$0")"

rm -rf bin obj            # чистая сборка каждый прогон
dotnet run                # 18 проверок; код возврата 1 при расхождении
