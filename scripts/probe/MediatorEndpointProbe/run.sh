#!/usr/bin/env bash
# Стенд-проверка фрагмента «Разминка» главы pt11: эндпоинт Minimal API с ISender параметром.
# Запуск: scripts/probe/MediatorEndpointProbe/run.sh   (нужен только dotnet)
PROBE="$(cd "$(dirname "$0")" && pwd)"                  # абсолютный путь к проекту
dotnet run --project "$PROBE"                           # печатает статус, id и сумму заказа
