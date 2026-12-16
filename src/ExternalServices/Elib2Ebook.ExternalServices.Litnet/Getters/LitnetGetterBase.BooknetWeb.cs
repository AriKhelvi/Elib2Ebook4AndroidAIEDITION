using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Web;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.ExternalServices.Litnet.Getters;

public abstract partial class LitnetGetterBase
{
    private bool _booknetWebSession;

    public override Task AuthorizeBrowserSession()
    {
        if (IsLitnet)
            throw new InvalidOperationException("Для Litnet требуется вход через Litnet ID. Откройте его карточку во вкладке «Сайты».");
        var session = BrowserSiteSession.FromSiteAuthSession(Config.Options.SiteSession);
        if (session == null || new Uri(session.SiteOrigin).Host != SystemUrl.Host)
            throw new InvalidOperationException("Не найден браузерный сеанс Booknet.");
        ClearBookCache();
        _booknetWebSession = true;
        return Task.CompletedTask;
    }

    private async Task<Book> GetBooknetWebBook(Uri input)
    {
        var url = SystemUrl.MakeRelativeUri(input.PathAndQuery);
        var doc = await GetBooknetWebDocument(url);
        var title = doc.QuerySelector(".bn_book__header-title")?.GetText()?.Trim();
        if (string.IsNullOrWhiteSpace(title))
            throw new InvalidOperationException("Booknet не вернул карточку книги. Проверьте доступ к ней в сохранённом аккаунте.");
        var authors = doc.QuerySelectorAll(".bn_book__header-author-item-name a")
            .Select(node => new Author(node.GetText().Trim(), BooknetSameOriginUrl(url, node.GetAttributeValue("href", ""))))
            .Where(author => !string.IsNullOrWhiteSpace(author.Name)).ToList();
        var book = new Book(url)
        {
            Title = title,
            Author = authors.FirstOrDefault() ?? new Author("Booknet"),
            CoAuthors = authors.Skip(1).ToList(),
            Seria = ReadBooknetSeries(doc, url),
            Annotation = WebUtilityText(doc.QuerySelector("meta[property='og:description']")?.GetAttributeValue("content", "")),
            Chapters = []
        };
        try
        {
            if (!Config.Options.NoChapters)
            {
                var bookId = GetId(url);
                var toc = new List<BooknetWebChapter>();
                foreach (var row in doc.QuerySelectorAll(".bn_book__chapters-item"))
                {
                    var href = row.QuerySelector("a.bn_book__chapters-item-link")?.GetAttributeValue("href", "");
                    var chapterUrl = BooknetSameOriginUrl(url, href);
                    var chapterTitle = row.QuerySelector(".bn_book__chapters-item-title")?.GetText()?.Trim();
                    if (chapterUrl == null || !chapterUrl.AbsolutePath.Contains("/reader/", StringComparison.Ordinal) ||
                        GetId(chapterUrl) != bookId || !long.TryParse(HttpUtility.ParseQueryString(chapterUrl.Query)["c"], out var id) || id <= 0 ||
                        string.IsNullOrWhiteSpace(chapterTitle))
                        throw new InvalidOperationException("Booknet вернул некорректное оглавление. Неполная книга не будет сохранена.");
                    toc.Add(new(id, chapterTitle, chapterUrl));
                }
                if (toc.Count == 0 || toc.Select(item => item.Id).Distinct().Count() != toc.Count)
                    throw new InvalidOperationException("Booknet не вернул полное оглавление. Проверьте книгу в браузере.");
                var chapters = new List<Chapter>();
                foreach (var chapter in SliceToc(toc, item => item.Title))
                {
                    Config.CancellationToken.ThrowIfCancellationRequested();
                    Config.Logger.LogInformation("Загружаю главу {Title} через сайт Booknet", chapter.Title);
                    var content = await GetBooknetWebChapter(chapter, bookId);
                    chapters.Add(new Chapter { Title = chapter.Title, Images = await GetImages(content, chapter.Url), Content = content.DocumentNode.InnerHtml });
                }
                book.Chapters = chapters;
            }
            var image = doc.QuerySelector("meta[property='og:image']")?.GetAttributeValue("content", "");
            if (!string.IsNullOrWhiteSpace(image) && Uri.TryCreate(url, HttpUtility.HtmlDecode(image), out var cover) && cover.Scheme == Uri.UriSchemeHttps)
                book.Cover = await SaveImage(cover);
            return book;
        }
        catch { book.Dispose(); throw; }
    }

    private async Task<HtmlDocument> GetBooknetWebChapter(BooknetWebChapter chapter, string bookId)
    {
        var doc = await GetBooknetWebDocument(chapter.Url);
        var reader = doc.QuerySelector(".reader-text");
        if (reader?.GetAttributeValue("data-chapter", "") != chapter.Id.ToString(CultureInfo.InvariantCulture) ||
            reader.GetAttributeValue("data-b", "") != bookId)
            throw new InvalidOperationException("Booknet не открыл выбранную главу. Проверьте доступ в сохранённом аккаунте.");
        var csrf = HttpUtility.HtmlDecode(doc.QuerySelector("meta[name='csrf-token']")?.GetAttributeValue("content", ""));
        if (string.IsNullOrWhiteSpace(csrf)) throw new InvalidOperationException("Booknet не выдал служебный токен чтения. Перехватите сеанс заново.");
        var text = new StringBuilder();
        string readSession = "";
        int? total = null;
        for (var page = 1; ; page++)
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            // Контракт Reader.render из официального common/js/reader.js. Страница HTML
            // содержит только начало главы: обязательно читаем все totalPages, не один фрагмент.
            using var request = new HttpRequestMessage(HttpMethod.Post, SystemUrl.MakeRelativeUri("/reader/get-page"))
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["chapterId"] = chapter.Id.ToString(CultureInfo.InvariantCulture), ["page"] = page.ToString(CultureInfo.InvariantCulture),
                    ["rsid"] = readSession, ["_csrf"] = csrf, ["font"] = "medium", ["theme"] = "",
                    ["screen_w"] = "1200", ["screen_h"] = "800", ["screen_d"] = "24", ["referrer"] = chapter.Url.ToString(), ["tz"] = "0"
                })
            };
            request.Headers.Referrer = chapter.Url;
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            using var response = await Config.Client.SendAsync(request, Config.CancellationToken);
            response.EnsureDownloadSuccess();
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(Config.CancellationToken), cancellationToken: Config.CancellationToken);
            var data = json.RootElement;
            if (BooknetInteger(data, "status") != 1)
                throw new InvalidOperationException("Booknet не разрешил чтение выбранной главы. Проверьте покупку и вход на сайте. Неполная книга не будет сохранена.");
            var pages = BooknetInteger(data, "totalPages");
            var last = data.TryGetProperty("isLastPage", out var lastValue) && lastValue.ValueKind == JsonValueKind.True;
            if (BooknetInteger(data, "idBook").ToString(CultureInfo.InvariantCulture) != bookId ||
                BooknetInteger(data, "page") != page || pages is < 1 or > 10000 || (total.HasValue && total != pages) || last != (page == pages))
                throw new InvalidOperationException("Booknet вернул несогласованные страницы главы. Неполная книга не будет сохранена.");
            total = pages;
            var html = data.TryGetProperty("data", out var body) && body.ValueKind == JsonValueKind.String ? body.GetString() : null;
            if (string.IsNullOrWhiteSpace(html)) throw new InvalidOperationException("Booknet вернул пустую страницу главы.");
            text.Append(html);
            if (text.Length > 16 * 1024 * 1024) throw new InvalidOperationException("Booknet вернул слишком большой текст главы.");
            if (last) return text.ToString().AsHtmlDoc();
            readSession = data.TryGetProperty("readSessionId", out var session) && session.ValueKind == JsonValueKind.String ? session.GetString() : "";
        }
    }

    private async Task<HtmlDocument> GetBooknetWebDocument(Uri uri)
    {
        using var response = await Config.Client.GetAsync(uri, Config.CancellationToken);
        response.EnsureDownloadSuccess();
        return (await response.Content.ReadAsStringAsync(Config.CancellationToken)).AsHtmlDoc();
    }

    private Uri BooknetSameOriginUrl(Uri origin, string href)
        => !string.IsNullOrWhiteSpace(href) && Uri.TryCreate(origin, HttpUtility.HtmlDecode(href), out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) && uri.Host == SystemUrl.Host ? uri : null;

    private static int BooknetInteger(JsonElement value, string name)
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var result) ? result : -1;

    private static string WebUtilityText(string value) => string.IsNullOrWhiteSpace(value) ? null : System.Net.WebUtility.HtmlEncode(HttpUtility.HtmlDecode(value)).CoverTag("p");
    private sealed record BooknetWebChapter(long Id, string Title, Uri Url);
}
