#!/usr/bin/env node
// Проверка подсветки блоков кода в главах книги.
//
// Зачем эта проверка появилась. В ch18-http-kestrel.html скрипты highlight.js были
// подключены в <head>, а вызов hljs.highlightAll() в конце <body> — забыт. Страница
// открывалась с чёрным, нераскрашенным кодом, и ни bookcheck.py (структура HTML), ни
// comment-check.py (комментарии) этого не видели: оба смотрят на текст, а не на то,
// что читатель видит на экране. Поэтому здесь три уровня проверки — страница, язык, блок:
//
//   1) СТРАНИЦА включает подсветку: подключён highlight.min.js, подключён стиль темы и
//      есть вызов hljs.highlightAll() (или hljs.highlightElement). Нет вызова — блоки
//      останутся без подсветки, как это и было в главе 18.
//   2) У каждого языка на странице есть грамматика: либо внутри сборки highlight.min.js
//      (csharp, bash, sql, json, yaml, xml, lua, javascript…), либо отдельным скриптом
//      <script src="…/languages/<язык>.min.js"> (dockerfile, protobuf…).
//   3) Каждый блок реально раскрашивается: в результате hljs есть хотя бы один span.hljs-*.
//      Если span-ов нет вовсе — это предупреждение, а не ошибка: у блока может просто не
//      быть что раскрашивать («$ docker images orders-api» — ни ключевых слов, ни
//      комментариев, ни строк), но может быть и неверный язык — тогда стоит посмотреть.
//      Для C# дополнительно проверяется, что //-комментарий не попал в span.hljs-params:
//      hljs отдаёт весь список параметров одним span, и «)» из такого комментария
//      закрывает его раньше времени, ломая подсветку всего блока.
//
// Блоки language-text / plaintext — это вывод программы, а не код: они не проверяются,
// и страница, где есть только такие блоки, страничные проверки не проходит (подсвечивать
// на ней нечего).
//
// Запуск:
//   node scripts/hljs-check.js              # все *.html в корне: только проблемы + итог
//   node scripts/hljs-check.js ch18-*.html  # указанные файлы: отчёт по каждому
//
// Код возврата 1, если найдена хотя бы одна проблема.

const fs = require('fs');
const path = require('path');

const ROOT = path.resolve(__dirname, '..');
const CACHE = path.join(__dirname, '.cache');
const HLJS = path.join(CACHE, 'highlight.min.js');
const CDN = 'https://cdn.jsdelivr.net/gh/highlightjs/cdn-release@11.9.0/build/';

// Блок кода: язык берётся из класса <code>, содержимое — до </code>.
const BLOCK = /<pre><code class="language-([\w+#.-]+)">([\s\S]*?)<\/code><\/pre>/g;

// Языки без грамматики: это вывод, раскрашивать нечего.
const PLAIN = new Set(['text', 'txt', 'plaintext']);

async function ensureHljs() {
  if (fs.existsSync(HLJS)) return require(HLJS);
  fs.mkdirSync(CACHE, { recursive: true });
  process.stderr.write(`скачиваю highlight.js в ${path.relative(ROOT, HLJS)} ...\n`);
  const res = await fetch(CDN + 'highlight.min.js');
  if (!res.ok) throw new Error(`не удалось скачать ${CDN}highlight.min.js: ${res.status}`);
  fs.writeFileSync(HLJS, Buffer.from(await res.arrayBuffer()));
  return require(HLJS);
}

function unescapeHtml(s) {
  return s.replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&quot;/g, '"')
    .replace(/&#39;/g, "'").replace(/&amp;/g, '&');
}

// Первая непустая строка блока — чтобы в отчёте было видно, о каком коде речь.
function firstLine(code) {
  return (code.split('\n').find(l => l.trim()) || '').trim().slice(0, 60);
}

function checkPage(hljs, file) {
  const full = path.isAbsolute(file) ? file : path.join(ROOT, file);
  const src = fs.readFileSync(full, 'utf8');
  const blocks = [...src.matchAll(BLOCK)].map(m => ({ lang: m[1], code: unescapeHtml(m[2]) }));
  const problems = [];
  const warnings = [];
  if (!blocks.length) return { blocks, problems, warnings };

  // Есть ли на странице что подсвечивать: одни блоки вывода — не повод требовать hljs.
  const highlightable = blocks.some(b => !PLAIN.has(b.lang));
  if (!highlightable) return { blocks, problems, warnings };

  // 1) Включится ли подсветка на странице вообще.
  if (!/highlight\.min\.js/.test(src)) {
    problems.push('не подключён highlight.min.js');
  }
  if (!/build\/styles\/[\w.-]+\.min\.css/.test(src)) {
    problems.push('не подключён стиль темы highlight.js — раскраска будет невидимой');
  }
  if (!/hljs\.highlightAll\(\)|hljs\.highlightElement\(/.test(src)) {
    problems.push('нет вызова hljs.highlightAll() — все блоки на странице останутся без подсветки');
  }

  // 2) Есть ли грамматика для каждого языка, который встречается на странице.
  const loaded = new Set([...src.matchAll(/languages\/([\w+#.-]+)\.min\.js/g)].map(m => m[1]));
  const missing = new Set();
  for (const { lang } of blocks) {
    if (PLAIN.has(lang) || hljs.getLanguage(lang) || loaded.has(lang)) continue;
    missing.add(lang);
  }
  for (const lang of missing) {
    problems.push(`язык «${lang}» не подсветится: грамматики нет ни в highlight.min.js, `
      + `ни в отдельном скрипте languages/${lang}.min.js`);
  }

  // 3) Раскрашивается ли каждый блок.
  blocks.forEach((b, i) => {
    // вывод (text) и язык без грамматики пропускаем — про второй уже сказано в п. 2
    if (PLAIN.has(b.lang) || !hljs.getLanguage(b.lang)) return;
    const html = hljs.highlight(b.code, { language: b.lang }).value;
    if (!/<span class="hljs-/.test(html)) {
      warnings.push(`блок #${i + 1} (${b.lang}, «${firstLine(b.code)}») без раскраски: `
        + 'hljs не нашёл ни одного токена — либо раскрашивать нечего, либо неверный язык');
    }
    if (b.lang === 'csharp') {
      const params = [...html.matchAll(/<span class="hljs-params">([\s\S]*?)<\/span>/g)]
        .map(m => unescapeHtml(m[1]));
      const broken = params.filter(p => p.includes('//') || /\)\s*$/.test(p));
      if (broken.length) {
        problems.push(`блок #${i + 1} (csharp, «${firstLine(b.code)}»): комментарий или «)» `
          + `попали в список параметров — ${broken
            .map(p => JSON.stringify(p.replace(/\s+/g, ' ').slice(0, 80))).join(', ')}`);
      }
    }
  });

  return { blocks, problems, warnings };
}

async function main() {
  const hljs = await ensureHljs();
  const explicit = process.argv.length > 2;
  const files = explicit
    ? process.argv.slice(2)
    : fs.readdirSync(ROOT).filter(f => f.endsWith('.html')).sort();

  let bad = 0;
  let warns = 0;
  let totalBlocks = 0;
  let pagesWithCode = 0;
  for (const file of files) {
    const rel = path.relative(ROOT, path.isAbsolute(file) ? file : path.join(ROOT, file));
    const { blocks, problems, warnings } = checkPage(hljs, file);
    if (blocks.length) pagesWithCode += 1;
    totalBlocks += blocks.length;
    bad += problems.length;
    warns += warnings.length;
    // Без аргументов печатаем только страницы с замечаниями, с аргументами — все запрошенные.
    if (!explicit && !problems.length && !warnings.length) continue;
    const langs = [...new Set(blocks.map(b => b.lang))].join(' ');
    console.log(`${rel}: блоков ${blocks.length}${langs ? ` (${langs})` : ''}, `
      + `проблем ${problems.length}, предупреждений ${warnings.length}`);
    problems.forEach(p => console.log(`  ✗ ${p}`));
    warnings.forEach(w => console.log(`  ⚠ ${w}`));
  }

  console.log(`\nстраниц с кодом ${pagesWithCode}, блоков ${totalBlocks}, `
    + `проблем ${bad}, предупреждений ${warns}`);
  if (bad) {
    console.log('подсветка сломана: см. пункты ✗ выше');
    process.exit(1);
  }
  console.log('подсветка в порядке: на каждой странице с кодом есть вызов hljs.highlightAll(), '
    + 'у каждого языка есть грамматика, «)» не рвёт список параметров');
  if (warns) {
    console.log('предупреждения ⚠ — блоки, где hljs не нашёл ни одного токена: '
      + 'обычно это команды без ключевых слов, но стоит взглянуть, тот ли у блока язык');
  }
}

main().catch(err => {
  console.error(err.message || err);
  process.exit(2);
});

