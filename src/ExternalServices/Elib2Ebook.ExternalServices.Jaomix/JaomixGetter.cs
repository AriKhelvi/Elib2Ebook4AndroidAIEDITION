using System.Text.RegularExpressions;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.DomainServices.Misc;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.ExternalServices.Jaomix;

public class JaomixGetter(BookGetterConfig config) : GetterBase(config)
{
    public const int MaximumCaptchaAttempts = 2;

    /// <summary>
    /// Оболочка ждёт ручной проверки, обновляет cookies этого задания в прежнем Client и подтверждает продолжение.
    /// Без callback CAPTCHA остаётся ошибкой. Повторно скачивать книгу или выбирать другой аккаунт здесь нельзя.
    /// </summary>
    public Func<JaomixCaptchaChallenge, CancellationToken, Task<bool>> ResolveCaptchaAsync { get; set; }

    protected override Uri SystemUrl => new("https://jaomix.ru/");

    protected override string GetId(Uri url)
        => url.GetSegment(1);

    public override async Task<Book> Get(Uri url)
    {
        url = SystemUrl.MakeRelativeUri($"/{GetId(url)}/");
        var doc = await Config.Client.GetHtmlDocWithTriesAsync(url);
        var title = doc.GetTextBySelector("h1");
        if (string.IsNullOrWhiteSpace(title))
            throw new InvalidOperationException($"Jaomix не вернул название книги ({url}); возможно ограничение доступа или изменение разметки.");

        var book = new Book(url)
        {
            Cover = await GetCover(doc, url), Chapters = await FillChapters(doc, url), Title = title, Author = new Author("Jaomix")
        };

        return book;
    }

    private async Task<IEnumerable<Chapter>> FillChapters(HtmlDocument doc, Uri url)
    {
        var result = new List<Chapter>();
        if (Config.Options.NoChapters)
        {
            return result;
        }

        foreach (var jaomixChapter in await GetToc(doc, url))
        {
            Config.Logger.LogInformation($"Загружаю главу {jaomixChapter.Title.CoverQuotes()}");
            var chapter = new Chapter();
            var chapterDoc = await GetChapter(jaomixChapter);
            chapter.Images = await GetImages(chapterDoc, url);
            chapter.Content = chapterDoc.DocumentNode.InnerHtml;
            chapter.Title = jaomixChapter.Title;

            result.Add(chapter);
        }

        return result;
    }

    private async Task<HtmlDocument> GetChapter(UrlChapter chapter)
    {
        var url = chapter.Url;
        HtmlDocument doc;
        var resolver = ResolveCaptchaAsync;
        for (var attempt = 0; ; attempt++)
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            // Тот же клиент и стек загрузки: полученные раньше главы и временные картинки остаются живы.
            using var response = await Config.Client.SendWithTriesAsync(() => new HttpRequestMessage(HttpMethod.Get, url),
                cancellationToken: Config.CancellationToken);
            var html = await response.Content.ReadAsStringAsync(Config.CancellationToken);
            doc = html.AsHtmlDoc();
            if (doc.QuerySelector("div.h-captcha, div.but-captcha") == null)
            {
                response.EnsureDownloadSuccess();
                break;
            }
            // 429 и ошибки сервера не маскируем предложением решить CAPTCHA.
            if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.Forbidden)
                response.EnsureDownloadSuccess();
            if (resolver == null)
                throw new InvalidOperationException($"Jaomix требует CAPTCHA ({url}); текст главы не получен.");
            if (attempt >= MaximumCaptchaAttempts)
                throw new InvalidOperationException("Jaomix повторно требует CAPTCHA после двух ручных проверок. Загрузка остановлена; неполная книга не сохранена.");
            response.Dispose();
            Config.Logger.LogInformation("Jaomix ожидает ручную проверку CAPTCHA для текущей главы. Уже полученные главы сохранены в текущем задании.");
            var challenge = new JaomixCaptchaChallenge(Guid.NewGuid(), url, chapter.Title, attempt + 1)
            {
                UserAgent = BrowserSiteSession.FromSiteAuthSession(Config.Options.SiteSession)?.UserAgent
                    ?? Config.Client.DefaultRequestHeaders.UserAgent.ToString()
            };
            var completed = await resolver(challenge, Config.CancellationToken).WaitAsync(Config.CancellationToken);
            Config.CancellationToken.ThrowIfCancellationRequested();
            if (!completed) throw new JaomixCaptchaCancelledException(Config.CancellationToken);
            Config.Logger.LogInformation("Ручная проверка подтверждена. Повторяю запрос только остановленной главы Jaomix.");
        }
        var content = doc.QuerySelector("div.themeform") ?? doc.QuerySelector("div.entry-content")
            ?? throw new InvalidOperationException($"Jaomix не вернул текст главы ({url}); возможно ограничение доступа или изменение разметки.");
        content.RemoveNodes("script, .adblock-service, .lazyblock");
        RemoveRepeatedTitle(doc, content, chapter.Title);
        if (string.IsNullOrWhiteSpace(content.GetText()) && content.QuerySelector("img") == null)
            throw new InvalidOperationException($"Jaomix вернул пустую главу ({url}).");
        return content.InnerHtml.AsHtmlDoc();
    }

    private static void RemoveRepeatedTitle(HtmlDocument doc, HtmlNode content, string title)
    {
        // В entry-content Jaomix иногда повторяет название из оглавления и h1.entry-title
        // обычным абзацем. Произвольную первую фразу и абзацы с разметкой оставляем.
        static string Normalize(string value) => Regex.Replace(value ?? "", @"\s+", " ").Trim();
        var expected = Normalize(title);
        if (content.HasClass("entry-content") &&
            Regex.IsMatch(expected, @"^(?:пролог|эпилог|(?:глава|часть|том) \d+(?:[.,]\d+)?)(?: *[:.—-].*)?$", RegexOptions.IgnoreCase) &&
            Normalize(doc.GetTextBySelector("h1.entry-title")) == expected)
        {
            var first = content.ChildNodes.FirstOrDefault(n => n.NodeType == HtmlNodeType.Element ||
                n.NodeType == HtmlNodeType.Text && !string.IsNullOrWhiteSpace(n.GetText()));
            if (first?.Name == "p" && first.ChildNodes.All(n => n.NodeType == HtmlNodeType.Text) &&
                Normalize(first.GetText()) == expected &&
                content.ChildNodes.Any(n => n != first && n.NodeType != HtmlNodeType.Comment && !string.IsNullOrWhiteSpace(n.GetText())))
            {
                ChapterContentCleaner.RemoveNodePreservingAnchors(first);
                return;
            }
        }
        ChapterContentCleaner.RemoveLeadingTitle(content, title);
    }

    private async Task<IEnumerable<UrlChapter>> GetToc(HtmlDocument doc, Uri url)
    {
        var chapters = ParseChapters(doc, url).ToList();
        // В текущей разметке сайт показывает только 50 новых глав. Остальные порции
        // загружает loadChaptList из собственного скрипта сайта; книгу определяет Referer.
        var pages = doc.QuerySelector("form.download-chapter .hiddenstab") != null
            ? Enumerable.Empty<string>() // Старая разметка уже содержит все скрытые порции.
            : doc.QuerySelectorAll("select.sel-toc option[value]").Select(o => o.Attributes["value"].Value).Distinct();
        foreach (var page in pages)
        {
            if (!int.TryParse(page, out var pageNumber) || pageNumber < 1)
                throw new InvalidOperationException("Jaomix вернул неизвестный формат пагинации оглавления.");
            if (pageNumber == 1) continue;
            using var response = await Config.Client.SendWithTriesAsync(() =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, SystemUrl.MakeRelativeUri("/wp-admin/admin-ajax.php"))
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["action"] = "loadpagenavchapstt", ["page"] = page
                    })
                };
                request.Headers.Referrer = url;
                return request;
            });
            response.EnsureDownloadSuccess();
            var next = ParseChapters((await response.Content.ReadAsStringAsync()).AsHtmlDoc(), url).ToList();
            if (next.Count == 0 || next.All(c => chapters.Any(existing => existing.Url == c.Url)))
                throw new InvalidOperationException($"Jaomix не вернул новые главы порции {page}; оглавление неполное, загрузка остановлена.");
            chapters.AddRange(next);
        }
        chapters = chapters.DistinctBy(c => c.Url).Reverse().ToList();
        if (chapters.Count == 0)
            throw new InvalidOperationException($"Jaomix не вернул доступного оглавления ({url}); пустая книга не будет сохранена.");
        Config.Logger.LogInformation($"Получено {chapters.Count} глав");

        return SliceToc(chapters, c => c.Title);
    }

    private Task<TempFile> GetCover(HtmlDocument doc, Uri bookUri)
    {
        var imagePath = doc.QuerySelector("div.img-book img")?.Attributes["src"]?.Value;
        return !string.IsNullOrWhiteSpace(imagePath) ? SaveImage(bookUri.MakeRelativeUri(imagePath)) : Task.FromResult(default(TempFile));
    }

    private static IEnumerable<UrlChapter> ParseChapters(HtmlDocument doc, Uri url)
    {
        return doc.QuerySelectorAll("form.download-chapter .hiddenstab .flex-dow-txt a[href], #chapters-book .flex-dow-txt a[href], .columns-toc .flex-dow-txt a[href]")
            .Select(a => new UrlChapter(url.MakeRelativeUri(a.Attributes["href"].Value), a.GetText()));
    }
}
