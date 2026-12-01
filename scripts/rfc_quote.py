#!/usr/bin/env python3
"""Точная цитата из RFC — без пересказа и без HTML-мусора.

Использование:
    python3 scripts/rfc_quote.py 7519 5.1      # раздел 5.1 «typ» в RFC 7519
    python3 scripts/rfc_quote.py 7515 4.1.4    # раздел 4.1.4 «kid» в RFC 7515

Текст RFC скачивается один раз в scripts/.cache/ и переиспользуется.
Печатается ровно тот раздел, на который ссылается глава, — его и цитируем.
"""
import os
import re
import sys
import urllib.request

CACHE = os.path.join(os.path.dirname(os.path.abspath(__file__)), '.cache')
HEADING = re.compile(r'^(\d+(?:\.\d+)*)\.\s+\S')      # заголовок раздела в теле документа
FOOTER = re.compile(r'\[Page \d+\]')
RUNNING = re.compile(r'^RFC \d+\s')


def download(num: str) -> str:
    os.makedirs(CACHE, exist_ok=True)
    path = os.path.join(CACHE, f'rfc{num}.txt')
    if not os.path.exists(path):
        url = f'https://www.rfc-editor.org/rfc/rfc{num}.txt'
        urllib.request.urlretrieve(url, path)
    return path


def section(num: str, sec: str) -> list[str]:
    lines = open(download(num), encoding='utf-8', errors='replace').read().splitlines()
    start = None
    for i, line in enumerate(lines):
        m = HEADING.match(line)
        # в оглавлении строки сдвинуты вправо, поэтому совпадение с начала строки — это тело
        if m and m.group(1) == sec:
            start = i
            break
    if start is None:
        raise SystemExit(f'раздел {sec} в RFC {num} не найден')
    out = []
    for line in lines[start:]:
        if out and HEADING.match(line):
            break
        if line.strip() == '\x0c' or RUNNING.match(line) or FOOTER.search(line):
            continue
        out.append(line.rstrip())
    return out


def main() -> int:
    if len(sys.argv) != 3:
        print(__doc__)
        return 2
    num, sec = sys.argv[1], sys.argv[2]
    print(f'# RFC {num}, раздел {sec}\n')
    print('\n'.join(section(num, sec)))
    return 0


if __name__ == '__main__':
    sys.exit(main())
