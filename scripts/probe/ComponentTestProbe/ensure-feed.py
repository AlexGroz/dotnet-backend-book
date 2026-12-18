#!/usr/bin/env python3
"""Собирает локальный NuGet-фид для стенда ComponentTestProbe (глава 13).

Пакеты Mvc.Testing и Testcontainers в офлайн-кеше отсутствуют, поэтому скрипт обходит замыкание
зависимостей по .nuspec и скачивает недостающие .nupkg с globalcdn.nuget.org в scripts/.cache/feed
(каталог .cache в .gitignore). Запуск: python3 ensure-feed.py <id.version> ...

Используется только в run.sh: на машине с обычным доступом к nuget.org этот шаг не нужен.
"""
import os, re, subprocess, sys, zipfile

HERE = os.path.dirname(os.path.abspath(__file__))                       # каталог стенда
FEED = os.path.normpath(os.path.join(HERE, '..', '..', '.cache', 'feed'))   # scripts/.cache/feed
CACHE = os.path.expanduser('~/.nuget/packages')                         # глобальный кеш NuGet
URL = 'https://globalcdn.nuget.org/packages/%s.%s.nupkg'                # зеркало пакетов

os.makedirs(FEED, exist_ok=True)


def nupkg_path(pid, ver):                                               # путь к .nupkg или None
    low = pid.lower()
    for p in (os.path.join(FEED, f'{low}.{ver}.nupkg'),
              os.path.join(CACHE, low, ver, f'{low}.{ver}.nupkg')):
        if os.path.exists(p) and zipfile.is_zipfile(p):
            return p                                                    # уже есть — не качаем
    out = os.path.join(FEED, f'{low}.{ver}.nupkg')                       # куда скачать
    r = subprocess.run(['curl', '-sL', '--max-time', '90', '-o', out, URL % (low, ver)], capture_output=True)
    if r.returncode != 0 or not os.path.exists(out) or not zipfile.is_zipfile(out):
        if os.path.exists(out):
            os.remove(out)
        print('FAIL', pid, ver)
        return None
    return out


def deps(path):                                                         # зависимости из .nuspec
    with zipfile.ZipFile(path) as z:
        name = [n for n in z.namelist() if n.endswith('.nuspec')][0]
        text = z.read(name).decode('utf-8', 'ignore')
    res = []
    for did, dver in re.findall(r'<dependency id="([^"]+)" version="([^"]+)"', text):
        ver = re.sub(r'[\[\]\(\)]', '', dver).split(',')[0].strip()     # «[8.0.1, )» -> «8.0.1»
        res.append((did, ver))
    return res


seen, queue, missing = set(), [(a, b) for a, b in (x.split('=') for x in sys.argv[1:])], []
while queue:                                                            # обход замыкания в ширину
    pid, ver = queue.pop()
    if (pid.lower(), ver) in seen:
        continue
    seen.add((pid.lower(), ver))
    path = nupkg_path(pid, ver)
    if not path:
        missing.append(f'{pid}={ver}')
        continue
    queue.extend(d for d in deps(path) if (d[0].lower(), d[1]) not in seen)

sys.exit(1 if missing else 0)                                           # код 1, если что-то не скачалось
