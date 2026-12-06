using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;
using Microsoft.Extensions.Logging;
using System.Text.RegularExpressions;

namespace Elib2Ebook.ExternalServices.Freedom.Getters;

public abstract class FreedomGetterBase(BookGetterConfig config) : GetterBase(config)
{
    public override async Task<Book> Get(Uri url)
    {
        url = await GetMainUrl(url);
        url = SystemUrl.MakeRelativeUri($"/ranobe/{GetId(url)}/");
        var doc = await Config.Client.GetHtmlDocWithTriesAsync(url);
        var title = (doc.QuerySelector("h1.entry-title") ?? doc.QuerySelector("div.book-info h1"))?.GetText();
        if (string.IsNullOrWhiteSpace(title))
            throw new InvalidOperationException($"{url.Host}: не найдено название книги ({url}); " +
                "возможно ограничение доступа или изменение разметки. Пустая книга не будет сохранена.");

        var book = new Book(url)
        {
            Cover = await GetCover(doc, url), Chapters = await FillChapters(doc, url), Title = title, Author = GetAuthor()
        };

        return book;
    }

    private async Task<Uri> GetMainUrl(Uri url)
    {
        if (url.GetSegment(1) == "ranobe")
        {
            return url;
        }

        var doc = await Config.Client.GetHtmlDocWithTriesAsync(url);
        var link = (doc.QuerySelector("div.bun2 a[href]") ?? doc.QuerySelector("#homepage[data-page=chapter] a[href*='/ranobe/']"))?.Attributes["href"]?.Value;
        if (string.IsNullOrWhiteSpace(link))
            throw new InvalidOperationException($"{url.Host}: не найдена ссылка на карточку книги ({url}).");
        return url.MakeRelativeUri(link);
    }

    private IEnumerable<UrlChapter> GetToc(HtmlDocument doc, Uri url)
    {
        var result = doc
            .QuerySelectorAll("div.li-col1-ranobe > a[href], div.chapterlinks div.chapterinfo > a[href]")
            .Select(a => new UrlChapter(url.MakeRelativeUri(a.Attributes["href"].Value), a.GetText()))
            .Reverse()
            .ToList();

        if (result.Count == 0)
            throw new InvalidOperationException($"{url.Host}: нет доступного оглавления ({url}); пустая книга не будет сохранена.");

        return SliceToc(result, c => c.Title);
    }

    private async Task<IEnumerable<Chapter>> FillChapters(HtmlDocument doc, Uri uri)
    {
        var result = new List<Chapter>();
        if (Config.Options.NoChapters)
        {
            return result;
        }

        var chapters = GetToc(doc, uri).ToList();
        // Проверяем уже выбранный диапазон целиком до загрузки: платная ссылка
        // не должна незаметно исчезнуть, превращая неполную книгу в успешную.
        if (chapters.Any(chapter => chapter.Url.AbsolutePath.TrimEnd('/') == "/podpiska"))
            throw new InvalidOperationException($"{uri.Host}: в выбранном диапазоне есть главы, требующие подписки. " +
                "Войдите в аккаунт с доступом или выберите доступный диапазон глав. Неполная книга не сохранена.");

        foreach (var urlChapter in chapters)
        {
            var chapter = new Chapter
            {
                Title = urlChapter.Title
            };

            Config.Logger.LogInformation($"Загружаю главу {urlChapter.Title.CoverQuotes()}");

            var chapterDoc = await GetChapter(urlChapter.Url);
            chapter.Images = await GetImages(chapterDoc, urlChapter.Url);
            EnsureChapterContent(chapterDoc, urlChapter.Url);
            chapter.Content = chapterDoc.DocumentNode.InnerHtml;

            result.Add(chapter);
        }

        if (result.Count == 0)
            throw new InvalidOperationException($"{uri.Host}: в выбранном диапазоне нет доступного текста; пустая книга не будет сохранена.");

        return result;
    }

    private async Task<HtmlDocument> GetChapter(Uri url)
    {
        var doc = await Config.Client.GetHtmlDocWithTriesAsync(url);
        var content = doc.QuerySelector("div.entry-content") ?? doc.QuerySelector("div.chapter-content")
            ?? throw new InvalidOperationException($"{url.Host}: не найден текст главы ({url}); возможно ограничение доступа или изменение разметки.");
        foreach (var notice in content.QuerySelectorAll("div.single-notice, a[href] .nav-subtitle"))
        {
            var text = Regex.Replace(notice.GetText(), @"\s+", " ").Trim();
            if (text.Contains("Для полного прочтения главы", StringComparison.OrdinalIgnoreCase)
                && text.Contains("авторизуйтесь", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{url.Host}: сайт выдал только часть главы и требует входа. " +
                    "Войдите через браузер во вкладке «Сайты», нажмите «Перехватить токен» и повторите загрузку. Неполная книга не сохранена.");
            if (text.Contains("Для чтения купите главу", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{url.Host}: выбранная глава требует покупки. " +
                    "Проверьте доступ выбранного аккаунта или уменьшите диапазон глав. Неполная книга не сохранена.");
        }
        var chapter = content.InnerHtml.AsHtmlDoc().RemoveNodes("div[class*=adv], script, style, template, head");
        EnsureChapterContent(chapter, url);
        return chapter;
    }

    private static void EnsureChapterContent(HtmlDocument chapter, Uri url)
    {
        // Как при импорте EPUB: изобразительная глава допустима, пустая разметка — нет.
        // Повторная проверка после GetImages учитывает удалённые или недоступные картинки.
        if (string.IsNullOrWhiteSpace(chapter.DocumentNode.GetText())
            && chapter.QuerySelector("img, image, svg, math, video, audio, object") == null)
            throw new InvalidOperationException($"{url.Host}: сайт вернул пустую главу. Проверьте доступ к выбранным главам " +
                "или уменьшите диапазон. Неполная книга не сохранена.");
    }

    private static Author GetAuthor()
    {
        return new Author("Ifreedom");
    }

    private Task<TempFile> GetCover(HtmlDocument doc, Uri uri)
    {
        var imagePath = (doc.QuerySelector("div.img-ranobe img") ?? doc.QuerySelector("div.book-img img"))?.Attributes["src"]?.Value;
        return !string.IsNullOrWhiteSpace(imagePath) ? SaveImage(uri.MakeRelativeUri(imagePath)) : Task.FromResult(default(TempFile));
    }
}
