#!/usr/bin/env python3
'''Проверка правила «каждая значащая строка кода — с комментарием».

Правило книги: в блоках language-csharp / language-bash / language-shell /
language-console каждая значащая строка заканчивается комментарием (// или #).
Значащей не считается строка, в которой после отрезания комментария остаются только
скобки, запятые и точка с запятой ({, }, });), а также пустые строки и строки
внутри многострочных строк (verbatim @"..." и raw string из трёх кавычек).
Блоки language-text — это вывод, а не код, они не проверяются.

Использование:
    python3 scripts/comment-check.py                 # все главы: рейтинг проблем
    python3 scripts/comment-check.py cs23-*.html     # только указанные файлы, exit 1 при проблемах

Запускать вместе с bookcheck.py и hljs-check.js перед коммитом.
'''

import glob
import re
import sys

BLOCK_RE = re.compile(r'<pre><code class="language-(csharp|bash|shell|console)">(.*?)</code></pre>', re.S)
STRUCT_RE = re.compile(r'^[\s{}()\[\];,]*$')
MAX_SHOW = 6          # сколько примеров показывать на файл
MAX_LINE = 110        # обрезка длинных строк в отчёте


def analyse_block(body, lang):
    """Строки без комментария: [(номер строки в блоке, текст)]."""
    bad = []
    in_raw = False          # внутри """…"""
    in_verb = False         # внутри @"…"
    for no, line in enumerate(body.split('\n'), 1):
        if in_raw:
            if '"""' in line:
                in_raw = False
            continue
        if in_verb:
            if line.count('"') % 2 == 1:
                in_verb = False
            continue
        if lang == 'csharp' and line.lstrip().startswith('#'):
            continue        # директива препроцессора (#if, #nullable, …)

        has_comment = False
        code_end = len(line)
        quote = None
        i = 0
        while i < len(line):
            c = line[i]
            if quote:
                if quote == '"' and line.startswith('\\"', i):
                    i += 2
                    continue
                if c == quote:
                    quote = None
                i += 1
                continue
            if lang == 'csharp':
                if line.startswith('"""', i):
                    in_raw = True
                    code_end = i
                    break
                if c == '@' and line[i + 1:i + 2] == '"':
                    end = line.find('"', i + 2)
                    if end == -1:
                        in_verb = True
                        code_end = i
                        break
                    i = end + 1
                    continue
                if line.startswith('//', i) or line.startswith('/*', i):
                    has_comment = True
                    code_end = i
                    break
            elif c == '#':
                has_comment = True
                code_end = i
                break
            if c in '"\'':
                quote = c
            i += 1

        if has_comment:
            continue        # строка закомментирована
        if STRUCT_RE.match(line[:code_end]):
            continue        # только скобки/запятые — комментировать нечего
        bad.append((no, line.strip()))
    return bad


def check_file(path):
    text = open(path, encoding='utf-8').read()
    blocks = 0
    bad = []
    for m in BLOCK_RE.finditer(text):
        blocks += 1
        lang = m.group(1)
        for no, src in analyse_block(m.group(2), lang):
            line_no = text[:m.start(2)].count('\n') + no + 1
            bad.append((line_no, src))
    return blocks, bad


def main():
    targets = sys.argv[1:]
    explicit = bool(targets)
    if not explicit:
        targets = sorted(glob.glob('ch*.html') + glob.glob('cs*.html') + glob.glob('pt*.html'))
    total_blocks = total_bad = 0
    for path in targets:
        blocks, bad = check_file(path)
        total_blocks += blocks
        total_bad += len(bad)
        if not bad:
            if explicit:
                print(f'{path}: блоков {blocks}, строк без комментария 0')
            continue
        print(f'{path}: блоков {blocks}, строк без комментария {len(bad)}')
        for line_no, src in bad[:MAX_SHOW]:
            print(f'   {line_no}: {src[:MAX_LINE]}')
        if len(bad) > MAX_SHOW:
            print(f'   … и ещё {len(bad) - MAX_SHOW}')
    print(f'\nвсего блоков {total_blocks}, строк без комментария {total_bad}')
    if explicit and total_bad:
        print('правило нарушено: каждая значащая строка кода должна иметь комментарий')
        return 1
    return 0


if __name__ == '__main__':
    sys.exit(main())
