using System.Net.Http.Json;
using System.Text;
using System.Web;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.ExternalServices.Litgorod.Types;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.ExternalServices.Litgorod;

public class LitgorodGetter(BookGetterConfig config) : GetterBase(config)
{
    protected override Uri SystemUrl => new("https://litgorod.ru/");

    public override async Task<Book> Get(Uri url)
    {
        url = SystemUrl.MakeRelativeUri($"/books/view/{GetId(url)}");
        Config.Client.DefaultRequestHeaders.Referrer = url;
        var doc = await Config.Client.GetHtmlDocWithTriesAsync(url);

        var book = new Book(url)
        {
            Cover = await GetCover(doc, url),
            Chapters = await FillChapters(doc, url),
            Title = doc.GetTextBySelector("div.b-book_item__name h1"),
            Author = GetAuthor(doc, url),
            CoAuthors = GetCoAuthors(doc, url),
            Annotation = doc.QuerySelector("div[data-tab-item=1] > p")?.InnerHtml,
            Seria = GetSeria(doc, url)
        };

        return book;
    }

    public override async Task Init()
    {
        using var response = await Config.Client.GetWithTriesAsync(SystemUrl);
        var doc = await response.Content.ReadAsStringAsync().ContinueWith(t => t.Result.AsHtmlDoc());

        var csrf = doc.QuerySelector("[name=csrf-token]")?.Attributes["content"]?.Value;
        if (string.IsNullOrWhiteSpace(csrf))
        {
            throw new ArgumentException("Не удалось получить csrf-token", nameof(csrf));
        }

        var browser = BrowserSiteSession.FromSiteAuthSession(Config.Options.SiteSession) != null;
        var xsrfCookie = browser ? Config.GetBrowserCookie(SystemUrl, "XSRF-TOKEN")
            : Config.CookieContainer.GetCookies(SystemUrl)["XSRF-TOKEN"]?.Value;
        if (!browser && string.IsNullOrWhiteSpace(xsrfCookie) && response.Headers.TryGetValues("Set-Cookie", out var cookies))
            xsrfCookie = cookies.FirstOrDefault(c => c.StartsWith("XSRF-TOKEN=", StringComparison.Ordinal))?.Split(';')[0]["XSRF-TOKEN=".Length..];
        if (string.IsNullOrWhiteSpace(xsrfCookie))
        {
            throw new ArgumentException("Не удалось получить XSRF-TOKEN", nameof(xsrfCookie));
        }

        var xsrf = HttpUtility.UrlDecode(xsrfCookie);

        Config.Client.DefaultRequestHeaders.Add("Accept", "application/json, text/plain, */*");
        Config.Client.DefaultRequestHeaders.Add("X-Requested-With", "XMLHttpRequest");
        if (browser)
        {
            Config.SetBrowserHeader(SystemUrl, "X-CSRF-TOKEN", csrf);
            Config.SetBrowserHeader(SystemUrl, "X-XSRF-TOKEN", xsrf);
        }
        else
        {
            Config.Client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
            Config.Client.DefaultRequestHeaders.Remove("X-XSRF-TOKEN");
            Config.Client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf);
            Config.Client.DefaultRequestHeaders.Add("X-XSRF-TOKEN", xsrf);
        }
    }

    public override async Task Authorize()
    {
        if (!Config.HasCredentials)
        {
            return;
        }

        var payload = new
        {
            email = Config.Options.Login, password = Config.Options.Password
        };

        var response = await Config.Client.PostAsJsonAsync(SystemUrl.MakeRelativeUri("login"), payload);
        var data = await response.Content.ReadFromJsonAsync<LitgorodAuthResponse>();
        if (string.IsNullOrWhiteSpace(data?.Message))
        {
            Config.Logger.LogInformation("Успешно авторизовались");
        }
        else
        {
            throw new Exception($"Не удалось авторизоваться. {data.Message}");
        }
    }

    private static Author GetAuthor(HtmlDocument doc, Uri url)
    {
        var a = doc.QuerySelector("div.b-book_item__author a");
        return new Author(a.GetText(), url.MakeRelativeUri(a.Attributes["href"].Value));
    }

    private static IEnumerable<Author> GetCoAuthors(HtmlDocument doc, Uri url)
    {
        return doc.QuerySelectorAll("div.b-book_item__author a").Skip(1).Select(a => new Author(a.GetText(), url.MakeRelativeUri(a.Attributes["href"].Value))).ToList();
    }

    private static Seria GetSeria(HtmlDocument doc, Uri url)
    {
        var a = doc.QuerySelector("div.b-book_item__cycle a");
        if (a != null)
        {
            return new Seria
            {
                Name = a.GetText(), Url = url.MakeRelativeUri(a.Attributes["href"].Value)
            };
        }

        return null;
    }

    private async Task<IEnumerable<Chapter>> FillChapters(HtmlDocument doc, Uri uri)
    {
        var result = new List<Chapter>();
        if (Config.Options.NoChapters)
        {
            return result;
        }

        foreach (var bookChapter in GetToc(doc, uri))
        {
            var chapter = new Chapter
            {
                Title = bookChapter.Title
            };

            Config.Logger.LogInformation($"Загружаю главу {bookChapter.Title.CoverQuotes()}");
            var chapterDoc = await GetChapter(bookChapter.Url);

            if (chapterDoc != null)
            {
                chapter.Images = await GetImages(chapterDoc, uri);
                chapter.Content = chapterDoc.DocumentNode.InnerHtml;
            }

            result.Add(chapter);
        }

        return result;
    }

    private async Task<HtmlDocument> GetChapter(Uri url)
    {
        using var response = await Config.Client.GetWithTriesAsync(url);
        if (response == null)
        {
            throw new InvalidOperationException($"Litgorod не вернул главу {url}");
        }
        response.EnsureDownloadSuccess();

        var doc = await response.Content.ReadAsStreamAsync().ContinueWith(t => t.Result.AsHtmlDoc());

        var content = doc.QuerySelector("book-reader");
        if (content == null)
        {
            throw new InvalidOperationException($"Litgorod не вернул текст главы {url}. Проверьте доступ к главе; неполная книга не будет сохранена.");
        }

        var sb = new StringBuilder();

        var chapterContent = doc.QuerySelector("book-reader").Attributes[":current_chapter"].Value;
        foreach (var paragraph in HttpUtility.HtmlDecode(chapterContent).Deserialize<LitgorodChapter>().Paragraphs)
        {
            sb.Append(paragraph.HtmlDecode());
        }

        return sb.AsHtmlDoc();
    }

    private IEnumerable<UrlChapter> GetToc(HtmlDocument doc, Uri url)
    {
        var result = doc
            .QuerySelectorAll("div.b-tab__content ul.list-unstyled a")
            .Select(a => new UrlChapter(url.MakeRelativeUri(a.Attributes["href"].Value), string.IsNullOrWhiteSpace(a.GetText()) ? "Без названия" : a.GetText()))
            .ToList();

        return SliceToc(result, c => c.Title);
    }

    private Task<TempFile> GetCover(HtmlDocument doc, Uri uri)
    {
        var imagePath = doc.QuerySelector("div.b-book_cover a[href]")?.Attributes["href"]?.Value ?? doc.QuerySelector("div.b-book_cover img")?.Attributes["src"]?.Value;
        return !string.IsNullOrWhiteSpace(imagePath) ? SaveImage(uri.MakeRelativeUri(imagePath)) : Task.FromResult(default(TempFile));
    }
}
