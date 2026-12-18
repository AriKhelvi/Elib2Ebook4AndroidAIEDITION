using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.DomainServices.Misc;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.ExternalServices.RoyalRoad;

public class RoyalRoadGetter(BookGetterConfig config) : SinglePassGetterBase(config)
{
    protected override Uri SystemUrl => new("https://royalroad.com/");

    private static Uri BookUrl(Uri url)
    {
        if (!url.IsAbsoluteUri || url.Scheme is not ("http" or "https") ||
            url.IdnHost is not ("royalroad.com" or "www.royalroad.com") ||
            !url.IsDefaultPort || url.UserInfo.Length != 0)
            throw new ArgumentException("Нужна ссылка на книгу Royal Road.", nameof(url));

        var parts = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[0] != "fiction" || !parts[1].All(char.IsAsciiDigit))
            throw new ArgumentException("Не удалось определить номер книги Royal Road.", nameof(url));

        // Сохраняем www и название книги. Из ссылки на главу берём адрес её книги.
        var card = new UriBuilder(url) { Scheme = Uri.UriSchemeHttps, Port = -1, Fragment = "" };
        var chapter = parts is [_, _, _, "chapter", _, ..] ? 3 : 2;
        if (parts.Length > chapter + 1 && parts[chapter] == "chapter" && parts[chapter + 1].All(char.IsAsciiDigit))
        {
            card.Path = "/" + string.Join("/", parts, 0, chapter);
            card.Query = "";
        }
        return card.Uri;
    }

    public override async Task<Book> Get(Uri url)
    {
        var card = BookUrl(url);
        var doc = await Config.Client.GetHtmlDocWithTriesAsync(card);

        // Параметры исходной ссылки не записываем в метаданные файла.
        var source = new Uri(card.GetLeftPart(UriPartial.Path));
        var book = new Book(source)
        {
            Cover = await GetCover(doc, source),
            Title = doc.GetTextBySelector("h1"),
            Author = GetAuthor(doc, source),
            Annotation = doc.QuerySelector("div.description div.hidden-content")?.InnerHtml,
        };

        return await CompleteBookAsync(book, () => FillChapters(doc, source));
    }

    private async Task<IEnumerable<Chapter>> FillChapters(HtmlDocument doc, Uri url)
    {
        var result = new List<Chapter>();
        if (Config.Options.NoChapters)
        {
            return result;
        }

        var toc = RoyalRoadTableOfContents.Read(doc, url);
        foreach (var bookChapter in SliceToc(toc, c => c.Title))
        {
            var chapter = new Chapter();
            Config.Logger.LogInformation($"Загружаю главу {bookChapter.Title.CoverQuotes()}");

            var chapterDoc = await GetChapter(bookChapter.Url);

            chapter.Title = bookChapter.Title;
            chapter.Images = await GetImages(chapterDoc, url);
            chapter.Content = chapterDoc.DocumentNode.InnerHtml.HtmlDecode();

            result.Add(chapter);
        }

        return result;
    }

    private async Task<HtmlDocument> GetChapter(Uri url)
    {
        var doc = await Config.Client.GetHtmlDocWithTriesAsync(url);
        var content = doc.QuerySelector("div.chapter-content");
        if (content == null || (string.IsNullOrWhiteSpace(content.GetText()) && content.QuerySelector("img") == null))
            throw new IncompleteBookException("Royal Road не вернул содержимое главы.");

        foreach (var node in content.QuerySelectorAll("p, span"))
        {
            node.Attributes.RemoveAll();
        }

        return content.InnerHtml.AsHtmlDoc();
    }

    /// <summary>Полное оглавление из HTML открытой карточки, без повторного запроса к сайту.</summary>
    public static IReadOnlyList<(Uri Url, string Title)> ParseTableOfContents(string html, Uri url)
    {
        var card = BookUrl(url);
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        return RoyalRoadTableOfContents.Read(doc, card);
    }

    private Author GetAuthor(HtmlDocument doc, Uri url)
    {
        var a = doc.QuerySelector("div.fic-header h4 a[href*=profile]");
        return a == null ?
            new Author("Royalroad") :
            new Author(a.GetText(), url.MakeRelativeUri(a.Attributes["href"].Value));
    }

    private Task<TempFile> GetCover(HtmlDocument doc, Uri uri)
    {
        var imagePath = doc.QuerySelector("div.cover-art-container img")?.Attributes["src"]?.Value;
        return !string.IsNullOrWhiteSpace(imagePath) ? SaveImage(uri.MakeRelativeUri(imagePath)) : Task.FromResult(default(TempFile));
    }
}
