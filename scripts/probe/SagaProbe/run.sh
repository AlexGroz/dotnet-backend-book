#!/usr/bin/env bash
# Стенд главы 7: порядок компенсаций в саге.
set -euo pipefail
cd "$(dirname "$0")"

dotnet run          # 5 проверок: ok/ПРОВАЛ и код возврата 1 при расхождении
