using System.Text;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.ExternalServices.RanobesCom;

public partial class RanobesComGetter(BookGetterConfig config) : GetterBase(config)
{
    protected override Uri SystemUrl => new("https://ranobes.com/");

    protected override string GetId(Uri url)
        => base.GetId(url).Split(".")[0];

    public override async Task<Book> Get(Uri url)
    {
        url = await GetMainUrl(url);
        url = SystemUrl.MakeRelativeUri($"/ranobe/{GetId(url)}.html");
        var doc = await Config.Client.GetHtmlDocWithTriesAsync(url);
        // Старый antibot8/ab.php удалён сайтом. Нельзя посылать туда запрос на каждой
        // обычной карточке и принимать HTML ошибки за JSON; проверку браузера не обходим.
        var titleNode = doc.QuerySelector("h1.title");
        var title = titleNode?.FirstChild?.InnerText?.Trim().HtmlDecode();
        if (string.IsNullOrWhiteSpace(title))
            throw new InvalidOperationException("Ranobes не вернул карточку книги. Возможна проверка браузера, ограничение доступа или изменение разметки.");

        var book = new Book(url)
        {
            Cover = await GetCover(doc, url),
            Chapters = await FillChapters(doc, url),
            Title = title,
            Author = new Author(doc.GetTextBySelector("span[itemprop=creator]") ?? "Ranobes"),
            Annotation = doc.QuerySelector("div[itemprop=description]")?.RemoveNodes("style")?.InnerHtml
        };

        return book;
    }

    private async Task<Uri> GetMainUrl(Uri url)
    {
        if (url.GetSegment(1) == "chapters" || !url.Segments.Last().EndsWith(".html"))
        {
            var doc = await Config.Client.GetHtmlDocWithTriesAsync(SystemUrl.MakeRelativeUri(url.AbsolutePath));
            return url.MakeRelativeUri(doc.QuerySelector("a[rel=up]").Attributes["href"].Value);
        }

        return url;
    }

    private async Task<IEnumerable<Chapter>> FillChapters(HtmlDocument doc, Uri url)
    {
        var result = new List<Chapter>();
        if (Config.Options.NoChapters)
        {
            return result;
        }

        foreach (var ranobeChapter in await GetToc(GetTocLink(doc, url)))
        {
            Config.Logger.LogInformation($"Загружаю главу {ranobeChapter.Title.CoverQuotes()}");
            var chapter = new Chapter();
            var chapterDoc = await GetChapter(ranobeChapter);
            chapter.Images = await GetImages(chapterDoc, url);
            chapter.Content = chapterDoc.DocumentNode.InnerHtml;
            chapter.Title = ranobeChapter.Title;

            result.Add(chapter);
        }

        return result;
    }

    private async Task<HtmlDocument> GetChapter(UrlChapter chapter)
    {
        var doc = await Config.Client.GetHtmlDocWithTriesAsync(chapter.Url);
        var sb = new StringBuilder();
        foreach (var node in doc.QuerySelectorAll("#arrticle > :not(.splitnewsnavigation)"))
        {
            var tag = node.Name == "#text" ? "p" : node.Name;
            if (tag == "img")
            {
                sb.Append(node.OuterHtml.Trim().CoverTag(tag));
            }
            else
            {
                if (node.InnerHtml?.Contains("window.yaContextCb") == false)
                {
                    sb.Append(node.InnerHtml.CoverTag(tag));
                }
            }
        }

        return sb.AsHtmlDoc().RemoveNodes(t => t.Name is "script" or "br" || t.Id?.Contains("yandex_rtb") == true);
    }

    private Task<TempFile> GetCover(HtmlDocument doc, Uri bookUri)
    {
        var imagePath = doc.QuerySelector("div.poster img")?.Attributes["src"]?.Value;
        return !string.IsNullOrWhiteSpace(imagePath) ? SaveImage(bookUri.MakeRelativeUri(imagePath)) : Task.FromResult(default(TempFile));
    }

}
