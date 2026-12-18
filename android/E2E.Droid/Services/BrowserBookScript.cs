namespace E2E.Droid.Services;

/// <summary>Снимок открытой страницы. Переходы, ожидание отрисовки и проверка адресов остаются в приложении.</summary>
internal static class BrowserBookScript
{
    public const string Contents = Reader + "(true)";
    public const string Chapter = Reader + "(false)";

    private const string Reader = """
        (function (contents) {
          "use strict";
          const maxChapters = 2000, maxSize = 3000000;
          const url = location.href;
          const fail = (error, retry = false) => JSON.stringify({ url, error, retry });
          const pending = () => fail(contents
            ? "Страница ещё загружается или оглавление не найдено."
            : "Страница ещё загружается или текст главы не найден.", true);
          const large = "На странице слишком много данных. Откройте отдельную часть книги.";
          const incomplete = "Оглавление показано не полностью. Откройте все главы на одной странице и повторите.";
          const limit = "В оглавлении больше 2000 глав. Откройте отдельную часть книги.";
          const blocked = "Сайт не открыл текст. Проверьте доступ к книге и сообщения на странице.";
          const stop = message => { throw new Error(message); };
          let size = 0;
          function reserve(length) {
            size += length;
            if (size > maxSize) stop(large);
          }
          const result = value => {
            const json = JSON.stringify(value);
            return json.length <= maxSize ? json : fail(large);
          };
          const all = (root, selector) => Array.from(root.querySelectorAll(selector));
          const ignore = 'form, input, textarea, select, button, [contenteditable], script, style, template, ' +
            'noscript, iframe, svg, canvas, [hidden], [inert], [aria-hidden="true"], details:not([open]), .sr-only, .visually-hidden';
          const noise = 'header, footer, aside, nav, [role="navigation"], [role="banner"], [role="dialog"], ' +
            '.header, .footer, .nav, .pagination, .pager, .menu, .breadcrumb, .chapter-nav, .chapter-navigation, .navigation, ' +
            '.ads, .ad, .advertisement, .advert, [data-ad], [id^="ad-"], .social-share, .share-buttons, ' +
            '.comments, #comments, .comment-list, .related, .recommendations, [rel~="next"], [rel~="prev"], ' +
            '.login, .user-menu, .account-menu, .cookie-banner, .cookie-consent, [data-ad-slot], [role="complementary"]';
          const toc = '#toc, .toc, [role="doc-toc"], [epub\\:type="toc"], #table-of-contents, .table-of-contents, ' +
            '#chapters, .chapters, #chapter-list, .chapter-list, .chapters-list, .chapter-listing, .book-toc, ' +
            '[data-toc], nav[aria-label*="оглавлен" i], nav[aria-label*="contents" i]';
          const hidden = new WeakMap();
          function shown(node) {
            if (!node) return true;
            if (hidden.has(node)) return !hidden.get(node);
            const style = getComputedStyle(node);
            const omit = node.matches(ignore) || style.display === "none" || style.visibility === "hidden" ||
              style.visibility === "collapse" || style.opacity === "0" || style.contentVisibility === "hidden" ||
              !shown(node.parentElement);
            hidden.set(node, omit);
            return !omit;
          }

          // Не используем HTML страницы и не читаем значения полей. Сохраняем абзацы, включая разделённые <br>.
          function walk(node, emit, omit, enter) {
            if (!shown(node) || (omit && node.matches(omit))) return;
            if (enter) enter(node);
            const style = getComputedStyle(node);
            const line = node.tagName === "BR" || /^(block|flex|grid|list-item|table-row|paragraph)$/.test(style.display);
            if (line) emit("\n");
            for (const item of node.childNodes) {
              if (item.nodeType === 1) walk(item, emit, omit, enter);
              else if (item.nodeType === 3 && style.fontSize !== "0px") {
                const value = item.nodeValue;
                if (value.length > maxSize) stop(large);
                emit(/^(pre|break-spaces)/.test(style.whiteSpace) ? value : value.replace(/\s+/g, " "));
              }
            }
            if (line) emit("\n");
          }
          const clean = s => s.replace(/[^\S\n]+/g, " ").replace(/ *\n[\s\n]*/g, "\n").trim();
          function label(node) {
            let value = "";
            if (node) walk(node, s => { value += s; if (value.length > 8192) stop(large); });
            return value.replace(/\s+/g, " ").trim();
          }
          function first(...selectors) {
            for (const selector of selectors) {
              const node = all(document, selector).find(shown);
              if (node) return node;
            }
          }
          function readText(root, title, markers) {
            let current = markers ? null : { title, text: "" };
            const single = current;
            walk(root, value => {
              if (!current) return;
              reserve(value.length);
              current.text += value;
            }, noise + ', .toc, #toc, [role="doc-toc"], .chapter-list, .table-of-contents', node => {
              if (markers && markers.has(node)) current = markers.get(node);
            });
            for (const part of markers ? markers.values() : [single]) {
              const lines = clean(part.text).split("\n");
              if (lines[0] === part.title) lines.shift();
              part.text = lines.join("\n").trim();
            }
            return single && single.text;
          }

          // Передаём общему парсеру Royal Road только публичные поля оглавления. Никаких DOM-скриптов.
          function royalContents() {
            const escape = s => s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");
            function chapterPath(href) {
              if (typeof href !== "string" || href.length > 4096) stop(incomplete);
              const link = new URL(href, url);
              if (!/^https:\/\/(www\.)?royalroad\.com$/.test(link.origin) || link.username || link.password)
                stop(incomplete);
              return link.pathname;
            }
            const count = all(document, 'span.label').filter(shown).map(label).find(s => /^[\d,]+ Chapters?$/i.test(s));
            let html = count ? '<span class="label">' + count + '</span>' : "";
            const source = window.chapters;
            if (Array.isArray(source) && source.length) {
              if (source.length > maxChapters) stop(limit);
              const chapters = source.map(c => {
                if (!c || typeof c.title !== "string" || c.title.length > 2048 ||
                    [c.id, c.order, c.hiddenCount].some(n => n != null && !Number.isSafeInteger(n)) ||
                    (c.isUnlocked != null && typeof c.isUnlocked !== "boolean")) stop(incomplete);
                const path = chapterPath(c.url);
                reserve(path.length + c.title.length);
                return { id: c.id ?? undefined, order: c.order ?? undefined,
                  title: c.title, url: path, isUnlocked: c.isUnlocked, hiddenCount: c.hiddenCount };
              });
              html += '<script>window.chapters = ' + JSON.stringify(chapters).replace(/</g, "\\u003c") + ';</script>';
            }
            const rows = all(document, 'tr.chapter-row').filter(shown);
            if (rows.length > maxChapters) stop(limit);
            if (!rows.length && !(Array.isArray(source) && source.length)) return "";
            html += '<table>';
            for (const row of rows) {
              const link = row.querySelector('a[href]');
              if (!link) stop(incomplete);
              const path = chapterPath(link.getAttribute("href")), title = label(link);
              reserve(path.length + title.length);
              html += '<tr class="chapter-row"><td><a href="' + escape(path) + '">' + escape(title) + '</a></td></tr>';
            }
            html += '</table>';
            if (all(document, '.table-footer .pagination-small li:not(.nav-arrow)').filter(shown).length > 1)
              html += '<div class="table-footer"><ul class="pagination-small"><li></li><li></li></ul></div>';
            return html;
          }

          function linksFromPage() {
            const lists = all(document, toc).filter(shown);
            const entries = new Map(), sections = new Map();
            const number = /^(?:chapter|ch\.?|глава|гл\.?|часть|эпизод|part|episode)\s*[№#.:–-]?\s*(\d+)/i;
            const navigation = /^(?:next|prev(?:ious)?|back|home|index|contents|about|reviews|read (?:first|last|latest)|главная|о книге|отзывы|далее|назад|следующ[а-я]*|предыдущ[а-я]*|оглавление|содержание|читать (?:сначала|последнюю)|войти|регистрация|комментарии|поделиться)(?:\s|$)/i;
            const chapterUrl = /(?:^|[/?#&_-])(?:chapters?|ch|glava|глава|part|episode)(?:[-_=/]?|\.)\d+/i;
            const roots = lists.length ? lists : [document];
            for (const root of roots) {
              if (lists.length && all(root, '.locked, [data-locked="true"], [aria-disabled="true"].chapter, .chapter-unavailable').some(shown))
                stop(blocked);
              for (const a of all(root, 'a[href]')) {
                if (!shown(a) || a.closest('footer, .pagination, .pager, .related, .recommendations, .comments, .ads, [download], [rel~="next"], [rel~="prev"]') ||
                    (!lists.length && a.closest(noise))) continue;
                const href = a.getAttribute('href').trim();
                const title = label(a);
                if (navigation.test(title)) continue;
                const resembles = number.test(title) || chapterUrl.test(href);
                if (!lists.length && !resembles) continue;
                if (!href || href === "#" || !title || a.getAttribute('aria-disabled') === 'true') {
                  if (resembles) stop(incomplete);
                  continue;
                }
                if (href.length > 4096) stop(large);
                let link;
                try { link = new URL(href, document.baseURI); } catch { if (resembles) stop(incomplete); continue; }
                if (link.protocol !== "https:" || link.origin !== location.origin || link.username || link.password ||
                    /\/(?:login|sign-in|logout|register|profile|users?|authors?|comments?|reviews?|settings|share|download)(?:\/|$)/i.test(link.pathname)) {
                  if (resembles) stop(incomplete);
                  continue;
                }
                const same = link.pathname === location.pathname && link.search === location.search;
                if (same && !link.hash) continue;
                if (!same && !/^#(?:\/|!)/.test(link.hash)) link.hash = "";
                if (entries.has(link.href)) continue;
                if (entries.size >= maxChapters) stop(limit);
                reserve(link.href.length + title.length);
                const part = { url: link.href, title };
                if (same) {
                  const id = decodeURIComponent(link.hash.slice(1));
                  const marker = document.getElementById(id) || all(document, "a[name]").find(n => n.name === id);
                  if (!marker || !shown(marker)) stop(incomplete);
                  part.text = "";
                  const scope = marker.closest("section, article, main, [role=main]") || marker.parentElement;
                  if (!sections.has(scope)) sections.set(scope, new Map());
                  sections.get(scope).set(marker, part);
                }
                entries.set(link.href, part);
              }
            }
            if (entries.size && (lists.length || entries.size > 1)) {
              if (first('.pagination a[href], .pager a, .load-more-chapters, [data-load-chapters], a[rel~="next"]') ||
                  all(document, '.pagination button, button.load-more-chapters, button[data-load-chapters]')
                    .some(button => !button.closest('form, [hidden], [disabled]') && shown(button.parentElement)))
                stop(incomplete);
              const counter = first('.chapter-count, [data-chapter-count], #chapter-count');
              if (counter) {
                const numbers = (counter.getAttribute("data-chapter-count") || label(counter))
                  .replace(/(\d)[, ](?=\d{3}\b)/g, "$1").match(/\d+/g);
                if (numbers && +numbers[numbers.length - 1] !== entries.size) stop(incomplete);
              }
              for (const [scope, markers] of sections) readText(scope, "", markers);
              const links = Array.from(entries.values());
              if (links.some(part => part.text === "")) stop(incomplete);
              const nums = links.map(link => number.exec(link.title));
              if (nums.every((m, i) => m && (!i || +m[1] < +nums[i-1][1]))) links.reverse();
              return links;
            }
            if (lists.length && !entries.size) stop(incomplete);
            return [];
          }
          try {
            if (document.readyState === "loading" || !document.body) return pending();
            const heading = contents ? first('.fic-header h1', '.book-title', 'h1', '.chapter-title') : first('.chapter-title', 'h1');
            const title = label(heading) || document.title.trim();
            const denial = /^(?:(?:just a moment|access denied|forbidden|not found|attention required|verify you are human|captcha|please wait|доступ (?:закрыт|ограничен|запрещён)|страница не найдена|проверка браузера)(?:$|[.!…|\n]|\s[-|])|(?:ошибка |error )?[45]\d\d\b)/i;
            if (denial.test(title) || denial.test(document.title.trim()) ||
                /\/(?:login|signin|sign-in|oauth|authorize|captcha|challenge)(?:\/|$)/i.test(location.pathname) ||
                first('#challenge-running, #cf-challenge-running, #challenge-stage, .cf-error-details, #cf-error-details, .access-denied, .paywall, .login-required, .chapter-locked, .error-page')) return fail(blocked);
            const data = { url, title, text: "", error: "" };
            if (contents) {
              data.author = label(first('.fic-header h4 a[href*="/profile/"]', '.book-author', '[itemprop="author"], [rel="author"]'));
              data.links = [];
              data.royalHtml = "";
              if (/^(www\.)?royalroad\.com$/.test(location.hostname) && /^\/fiction\/\d+(?:\/[^/]+)?\/?$/.test(location.pathname)) {
                data.royalHtml = royalContents();
                return data.royalHtml ? result(data) : pending();
              }
              if (all(document, toc).some(list => shown(list) && (list.closest('[aria-busy="true"]') ||
                  all(list, '.loading, .skeleton').some(shown)))) return pending();
              data.links = linksFromPage();
              if (data.links.length) return result(data);
              // Одиночная глава с переходом дальше не должна попасть в историю как целая книга.
              if (first('a[rel~="next"], a[rel~="prev"], .chapter-nav, .chapter-navigation, .next-chapter, .prev-chapter'))
                return fail("Открыта отдельная часть. Укажите ссылку на полное оглавление книги.");
            }
            const root = first('.chapter-content, #chapter-content', '[itemprop="articleBody"]',
              '.chapter-text, .chapter-body, #chapter-text, .reader-content, #reader-content, .entry-content, .article-body, .post-content',
              'article', 'main, [role="main"]');
            if (!root || (root.matches('main, [role="main"]') && !root.querySelector('p, br')) ||
                root.closest('[aria-busy="true"]') || all(root, '[aria-busy="true"], .loading, .skeleton').some(shown))
              return pending();
            data.text = readText(root, title);
            if ((data.text.length < 512 && denial.test(data.text)) ||
                /^(?:sign in to read|log in to read|subscribe to (?:read|unlock)|войдите,? чтобы|для (?:чтения|доступа) (?:войдите|необходимо)|глава недоступна)/i.test(data.text))
              return fail(blocked);
            return data.text.length >= 20 && /\p{L}/u.test(data.text) ? result(data) : pending();
          } catch (e) {
            return fail([limit, large, incomplete, blocked].includes(e?.message) ? e.message : "Не удалось разобрать открытую страницу.");
          }
        })
        """;
}
