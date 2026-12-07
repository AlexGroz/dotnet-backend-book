#!/usr/bin/env bash
# Стенд главы 9: шлюз на YARP перед двумя сервисами (одним процессом).
set -euo pipefail
cd "$(dirname "$0")"

dotnet build -v q --nologo                      # собираем стенд
dotnet run --no-build > /tmp/gatewayprobe.log 2>&1 &   # три хоста: 5300 шлюз, 5301 orders, 5302 payments
PID=$!                                          # pid процесса, чтобы погасить его в конце
trap 'kill $PID 2>/dev/null || true' EXIT       # гасим всегда, даже при ошибке

# ждём, пока шлюз начнёт отвечать (не дольше 30 секунд)
for i in $(seq 1 30); do
  curl -sf -o /dev/null http://127.0.0.1:5300/orders/1 && break
  sleep 1
done

echo '--- через шлюз: /orders/42'               # маршрут orders, префикс снят
curl -s http://127.0.0.1:5300/orders/42; echo
echo '--- через шлюз: /payments/7'              # маршрут payments
curl -s http://127.0.0.1:5300/payments/7; echo
echo '--- шлюз: путь вне маршрутов'             # чего нет в маршрутах — того нет вообще
curl -s -o /dev/null -w 'code=%{http_code}\n' http://127.0.0.1:5300/
echo '--- напрямую в сервис, мимо шлюза'         # шлюз не сетевая защита
curl -s http://127.0.0.1:5301/direct; echo
echo '--- маршрут в мёртвый кластер'            # экземпляр недоступен
curl -s -o /dev/null -w 'code=%{http_code}\n' http://127.0.0.1:5300/broken/x
