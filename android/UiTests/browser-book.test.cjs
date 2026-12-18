// Запускаем обе настоящие IIFE WebView на локальных разметках. CSP запрещает внешние ресурсы.
// Chromium есть на ubuntu-latest. На машине без Chromium остаётся проверка синтаксиса и API.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { pathToFileURL } = require('node:url');
const { spawnSync } = require('node:child_process');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname, '../E2E.Droid/Services/BrowserBookScript.cs'), 'utf8');
const reader = source.split('"""')[1].trim().replace(/<\/script>/gi, '<\\/script>');
const script = name => reader + source.match(new RegExp(name + ' = Reader \\+ "([^"]+)";'))[1];
const contents = script('Contents'), chapter = script('Chapter');

test('чтение страницы не требует сетевого доступа и не меняет открытый документ', () => {
    for (const js of [contents, chapter]) {
        assert.doesNotMatch(js, /fetch\(|XMLHttpRequest|localStorage|sessionStorage|document\.cookie|\.click\(|\.innerHTML|\.outerHTML|\.value\b|\.submit\(/);
        const data = JSON.parse(vm.runInNewContext(js, { location: { href: 'https://book.example/' }, document: { readyState: 'loading' } }));
        assert.ok(data.error && data.retry);
    }
});

const browser = [
    process.env.CHROME_BIN, '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/usr/bin/chromium',
    '/usr/bin/chromium-browser', '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
    ...['ProgramFiles', 'ProgramFiles(x86)', 'LOCALAPPDATA'].flatMap(name => process.env[name] ? [
        path.join(process.env[name], 'Google/Chrome/Application/chrome.exe'),
        path.join(process.env[name], 'Microsoft/Edge/Application/msedge.exe')
    ] : [])
].find(file => file && fs.existsSync(file));

test('оглавления и текст в Chromium', { skip: !browser && 'Chromium не установлен' }, t => {
    const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'e2e-browser-test-'));
    try {
        const fixtures = [];
        function page(body, options = {}) {
            return fixtures.push({ body, url: 'https://book.example/work/', ...options }) - 1;
        }
        const toc = page('<h1>Путь</h1><a rel="author">Писатель</a>' +
            '<nav class="toc"><a href="part-2">Глава 2</a><a href="part-1">Глава 1</a>' +
            '<a href="part-1">Повтор</a><a href="/profile/1">Автор</a></nav><a href="/chapter-100">Из другой книги</a>');
        const generic = page('<nav><a href="/chapter-50">Глава 50</a></nav>' +
            '<ul><li><a href="chapter/1">Начало</a></li><li><a href="chapter/2">Конец</a></li></ul>');
        const article = '<article><h1>Заголовок</h1><p>Первый <em>абзац</em>.</p><aside>Убрать</aside>' +
            '<nav>Меню</nav><form>Учётная запись<input value="secret"></form><p hidden>Скрыт</p>' +
            '<p style="display:none">Скрыт</p><p style="opacity:0">Скрыт</p><p class="ad">Реклама</p>' +
            '<p>Абзац 2<br>Новая строка.</p><footer>Контакты</footer></article>';
        const single = page(article);
        const body = page(article + '<div class="chapter-content"><p>А вот и правильное содержание главы.</p></div>', { chapter: true });
        const local = page('<nav id="toc"><a href="#c1">Глава 1</a><a href="#c2">Глава 2</a></nav>' +
            '<article><h2 id="c1">Глава 1</h2><p>Один.</p><h2 id="c2">Глава 2</h2><p>Два.</p></article><p>За пределами текста.</p>');
        const failures = [
            page(article + '<a rel="next" href="2">Следующая глава</a>'),
            page('<div id="toc"><a href="#c1">Глава 1</a></div>'),
            page('<ul class="chapter-list"><li><a href="1">Раз</a></li></ul><div class="pagination"><a href="?page=2">2</a></div>'),
            page('<div class="toc"><a href="1">Раз</a></div><span class="chapter-count">1 из 2</span>'),
            page('<div class="toc"><a href="1">Раз</a><span class="locked">Глава 2</span></div>'),
            page('<div class="toc"><a href="1">Раз</a></div><button class="load-more-chapters">Ещё</button>'),
            page('<div class="toc"><a href="1">Раз</a><a href="https://foreign.example/chapter/2">Глава 2</a></div>'),
            page('<h1>Access Denied</h1>' + article, { chapter: true }),
            page('<section class="paywall">Подписка</section>' + article),
            page('<article></article>', { chapter: true, oversized: true }),
            page('<ul class="chapter-list">' + Array.from({ length: 2001 }, (_, i) => '<a href="' + i + '">Глава ' + i + '</a>').join('') + '</ul>')
        ];
        const pending = page('<div class="chapter-content" aria-busy="true">Глава уже загружается, осталось подождать.</div>', { chapter: true });
        const pendingToc = page('<div class="chapter-list" aria-busy="true"><a href="1">Раз</a></div>');
        const royal = { url: 'https://www.royalroad.com/fiction/42/test' };
        const table = '<div class="fic-header"><h1>Дорога</h1><h4><a href="/profile/42">Автор</a></h4></div>' +
            '<span class="label">2 Chapters</span><table><tr class="chapter-row"><td><a href="/fiction/42/test/chapter/1/one?key=secret">Раз</a></td></tr></table>' +
            '<div class="table-footer"><ul class="pagination-small"><li>1</li><li>2</li></ul></div><p>Личные сведения</p>';
        const rr = page(table, { ...royal, chapters: [
            { title: 'Раз', id: 1, order: 1, url: '/fiction/42/test/chapter/1/one', other: 'secret' },
            { title: 'Два </script>', id: 2, order: 2, url: '/fiction/42/test/chapter/2/two', isUnlocked: true }
        ] });
        const fallback = page(table, royal);
        // У тестов намеренно отдельный адрес и пустой профиль, нет пользовательских сеансов.
        const json = JSON.stringify(fixtures).replace(/</g, '\\u003c');
        const file = path.join(tmp, 'test.html');
        fs.writeFileSync(file, '<!doctype html><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src \'none\'; script-src \'unsafe-inline\'; style-src \'unsafe-inline\'; base-uri https:">' +
            '<base><body><script>document.addEventListener("DOMContentLoaded", () => {' +
            'const answers = ' + json + '.map(f => { const location = new URL(f.url); document.querySelector("base").href = f.url;' +
            'document.body.innerHTML = f.body; window.chapters = f.chapters;' +
            'if(f.oversized) document.querySelector("article").textContent = "x".repeat(3000001);' +
            'return JSON.parse(f.chapter ? ' + chapter + ' : ' + contents + '); });' +
            'document.body.textContent = encodeURIComponent(JSON.stringify(answers)); });</script>', 'utf8');
        const run = spawnSync(browser, ['--headless', '--no-first-run', '--no-default-browser-check', '--disable-background-networking',
            '--user-data-dir=' + path.join(tmp, 'profile'), '--dump-dom', pathToFileURL(file).href],
            { encoding: 'utf8', windowsHide: true, timeout: 30000, stdio: ['ignore', 'pipe', 'pipe'] });
        // У некоторых Linux-контейнеров нет поддержки песочницы Chromium. Не отключаем её даже для тестов.
        if (run.status !== 0 && /No usable sandbox|Running as root without --no-sandbox|Failed to move to new namespace/i.test(run.stderr))
            return t.skip('Среда не позволяет запустить песочницу Chromium');
        assert.ifError(run.error);
        assert.equal(run.status, 0, run.stderr);
        const payload = run.stdout.match(/<body>([^<]+)<\/body>/);
        assert.ok(payload, 'Браузер не вернул результат проверки');
        const pages = JSON.parse(decodeURIComponent(payload[1]));
        assert.equal(pages[toc].title, 'Путь');
        assert.equal(pages[toc].author, 'Писатель');
        assert.deepEqual(pages[toc].links.map(e => e.url), ['https://book.example/work/part-1', 'https://book.example/work/part-2']);
        assert.deepEqual(pages[generic].links.map(e => e.title), ['Начало', 'Конец']);
        assert.equal(pages[single].text, 'Первый абзац.\nАбзац 2\nНовая строка.');
        assert.equal(pages[body].text, 'А вот и правильное содержание главы.');
        assert.deepEqual(pages[local].links.map(e => e.text), ['Один.', 'Два.']);
        for (const index of failures) assert.ok(pages[index].error && !pages[index].retry, 'Страница ' + index);
        assert.ok(pages[pending].retry);
        assert.ok(pages[pendingToc].retry);
        assert.equal(pages[rr].author, 'Автор');
        assert.match(pages[rr].royalHtml, /window\.chapters = .*chapter\/2\/two/);
        assert.doesNotMatch(pages[rr].royalHtml, /secret|Личные сведения|Два <\/script>/);
        assert.match(pages[fallback].royalHtml, /2 Chapters.*chapter-row.*pagination-small/);
        assert.doesNotMatch(pages[fallback].royalHtml, /secret|Личные сведения|<script>/);
    } finally {
        fs.rmSync(tmp, { recursive: true, force: true, maxRetries: 3 });
    }
});
