#!/usr/bin/env bash
# Стенд главы 33–35: документ OpenAPI собирается при сборке, без запуска сервера.
set -euo pipefail
cd "$(dirname "$0")"
rm -rf openapi bin obj                      # чистый прогон: ни документов, ни артефактов
 dotnet build -v q --nologo                  # сборка: здесь и генерируются документы
echo "--- что появилось:"                     # печатаем результат
ls -l openapi                                # два файла: public и admin
# проверяем содержимое: пути, ответы и формат decimal
python3 - <<'PY'
import json, glob
for f in sorted(glob.glob('openapi/*.json')):
    d = json.load(open(f))
    print(f, len(open(f,'rb').read()), 'байт; title =', d['info']['title'], '; путей:', len(d['paths']))
    for p, ms in d['paths'].items():
        for m, op in ms.items():
            print('  ', m.upper(), p, sorted(op['responses']))
PY
