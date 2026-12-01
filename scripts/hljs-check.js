#!/usr/bin/env node
// Проверка подсветки C#-блоков в главах.
//
// Зачем: highlight.js (грамматика csharp) отдаёт весь список параметров метода одним
// span.hljs-params и внутри него ничего не разбирает. Поэтому //-комментарий внутри
// списка параметров не окрашивается, а скобка «)» из такого комментария закрывает span
// раньше времени и ломает подсветку всего блока.
//
// Запуск: node scripts/hljs-check.js [файл.html ...]   (по умолчанию — все *.html в корне)
// Код возврата 1, если найден проблемный блок.

const fs = require('fs');
const path = require('path');

const ROOT = path.resolve(__dirname, '..');
const CACHE = path.join(__dirname, '.cache');
const HLJS = path.join(CACHE, 'highlight.min.js');
const CDN = 'https://cdn.jsdelivr.net/gh/highlightjs/cdn-release@11.9.0/build/highlight.min.js';

async function ensureHljs() {
  if (fs.existsSync(HLJS)) return require(HLJS);
  fs.mkdirSync(CACHE, { recursive: true });
  process.stderr.write(`скачиваю highlight.js в ${path.relative(ROOT, HLJS)} ...\n`);
  const res = await fetch(CDN);
  if (!res.ok) throw new Error(`не удалось скачать ${CDN}: ${res.status}`);
  fs.writeFileSync(HLJS, Buffer.from(await res.arrayBuffer()));
  return require(HLJS);
}

function unescapeHtml(s) {
  return s.replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&quot;/g, '"').replace(/&#39;/g, "'").replace(/&amp;/g, '&');
}

async function main() {
  const hljs = await ensureHljs();
  const files = process.argv.length > 2
    ? process.argv.slice(2)
    : fs.readdirSync(ROOT).filter(f => f.endsWith('.html')).sort();

  let bad = 0;
  for (const file of files) {
    const full = path.isAbsolute(file) ? file : path.join(ROOT, file);
    const src = fs.readFileSync(full, 'utf8');
    const blocks = [...src.matchAll(/<pre><code class="language-csharp">([\s\S]*?)<\/code><\/pre>/g)].map(m => m[1]);
    const problems = [];
    blocks.forEach((raw, i) => {
      const html = hljs.highlight(unescapeHtml(raw), { language: 'csharp' }).value;
      const params = [...html.matchAll(/<span class="hljs-params">([\s\S]*?)<\/span>/g)].map(m => unescapeHtml(m[1]));
      const broken = params.filter(p => p.includes('//') || /\)\s*$/.test(p));
      if (broken.length) {
        const firstLine = unescapeHtml(raw).split('\n').find(l => l.trim()) || '';
        problems.push(`  блок #${i + 1} (${firstLine.trim().slice(0, 60)}): ${broken
          .map(p => JSON.stringify(p.replace(/\s+/g, ' ').slice(0, 80))).join(', ')}`);
      }
    });
    bad += problems.length;
    const rel = path.relative(ROOT, full);
    console.log(`${rel}: C#-блоков ${blocks.length}, проблем ${problems.length}`);
    problems.forEach(p => console.log(p));
  }
  if (bad) {
    console.log(`\nнайдено ${bad} проблемных блоков: комментарий не должен попадать в список параметров`);
    process.exit(1);
  }
  console.log('\nвсё чисто: внутри списков параметров нет //-комментариев и «съеденных» скобок');
}

main().catch(err => {
  console.error(err.message || err);
  process.exit(2);
});
