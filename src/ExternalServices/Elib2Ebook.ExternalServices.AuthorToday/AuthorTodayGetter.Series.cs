using System.Globalization;
using System.Text.RegularExpressions;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;

namespace Elib2Ebook.ExternalServices.AuthorToday;

public partial class AuthorTodayGetter
{
    public bool CanGetSeries(Uri url) => IsSeriesUrl(url) || TrySeriesBookId(url, out _);

    public bool IsSeriesUrl(Uri url) => TrySeriesId(url, out _);

    public async Task<IReadOnlyList<BookSeriesLink>> FindSeriesAsync(Uri bookOrSeriesUrl)
    {
        Config.CancellationToken.ThrowIfCancellationRequested();
        if (TrySeriesId(bookOrSeriesUrl, out var seriesId))
        {
            var canonical = AuthorSeriesUrl(seriesId);
            var document = await ReadSeriesHtmlAsync(canonical);
            return [new BookSeriesLink(canonical, ReadSeriesPanel(document).Title)];
        }
        if (!TrySeriesBookId(bookOrSeriesUrl, out var bookId))
            throw new ArgumentException("Укажите книгу или цикл Author.Today.", nameof(bookOrSeriesUrl));
        var doc = await ReadSeriesHtmlAsync(new Uri(SystemUrl, $"/work/{bookId}"));
        var metadata = doc.QuerySelector(".book-meta-panel");
        if (metadata?.QuerySelector(".book-title") == null)
            throw new InvalidDataException("Author.Today не вернул карточку книги для поиска цикла.");

        var links = new Dictionary<long, BookSeriesLink>();
        foreach (var link in metadata.QuerySelectorAll("a[href*='/work/series/']"))
        {
            if (!Uri.TryCreate(SystemUrl, HtmlEntity.DeEntitize(link.GetAttributeValue("href", "")), out var target) ||
                !TrySeriesId(target, out var id) || string.IsNullOrWhiteSpace(link.GetText()))
                throw new InvalidDataException("Author.Today вернул некорректную ссылку на цикл.");
            links.TryAdd(id, new BookSeriesLink(AuthorSeriesUrl(id), link.GetText().Trim()));
            if (links.Count > BookSeriesLimits.MaximumSeries)
                throw new InvalidDataException("У книги слишком много циклов: список не будет обрезан.");
        }
        return links.Values.ToArray();
    }

    public async Task<BookSeries> GetSeriesAsync(Uri seriesUrl)
    {
        if (!TrySeriesId(seriesUrl, out var id))
            throw new ArgumentException("Укажите ссылку на цикл Author.Today.", nameof(seriesUrl));
        var canonical = AuthorSeriesUrl(id);
        var pageUrl = canonical;
        var lastKnownPage = 1;
        var pages = new HashSet<string>(StringComparer.Ordinal);
        var identities = new HashSet<string>(StringComparer.Ordinal);
        var books = new List<SeriesBook>();
        string title = null;
        while (pageUrl != null)
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            if (pages.Count >= BookSeriesLimits.MaximumPages || !pages.Add(pageUrl.AbsoluteUri))
                throw new InvalidDataException("Author.Today повторил страницу цикла или превысил лимит страниц. Список неполный.");
            var doc = await ReadSeriesHtmlAsync(pageUrl);
            var panel = ReadSeriesPanel(doc);
            if (title != null && !string.Equals(title, panel.Title, StringComparison.Ordinal))
                throw new InvalidDataException("Author.Today изменил цикл во время чтения списка книг.");
            title = panel.Title;
            var rows = panel.List.QuerySelectorAll(".book-row").Where(row => row.ParentNode == panel.List).ToArray();
            if (rows.Length == 0)
                throw new InvalidDataException("Author.Today не вернул книги цикла. Пустая страница не считается полным списком.");
            foreach (var row in rows)
            {
                var link = row.QuerySelector(".book-row-content .book-title a[href]") ?? row.QuerySelector(".book-title a[href]");
                if (link == null || string.IsNullOrWhiteSpace(link.GetText()) ||
                    !Uri.TryCreate(SystemUrl, HtmlEntity.DeEntitize(link.GetAttributeValue("href", "")), out var target) ||
                    !TryListedBookUrl(target, out var bookUrl, out var unsupported))
                    throw new InvalidDataException("Author.Today вернул некорректную книгу в цикле.");
                if (!identities.Add(bookUrl.AbsoluteUri))
                    throw new InvalidDataException("Author.Today повторил книгу при чтении страниц цикла. Полнота списка не подтверждена.");
                if (books.Count >= BookSeriesLimits.MaximumBooks)
                    throw new InvalidDataException("В цикле больше допустимого числа книг. Список не будет обрезан.");
                books.Add(new SeriesBook(bookUrl, link.GetText().Trim())
                {
                    Author = row.QuerySelector(".book-author")?.GetText()?.Trim(),
                    NumberLabel = row.QuerySelector(".label-row-index")?.GetText()?.Trim(),
                    UnsupportedReason = unsupported
                });
            }
            pageUrl = NextSeriesPage(panel.Panel, pageUrl, id, ref lastKnownPage);
        }
        return new BookSeries(new BookSeriesLink(canonical, title), books, true) { ExpectedCount = books.Count };
    }

    private async Task<HtmlDocument> ReadSeriesHtmlAsync(Uri url)
    {
        // Публичный HTML подтверждён 06.12.2026. /v1/work/.../details без входа отвечает 401.
        using var response = await Config.Client.GetAsync(url, Config.CancellationToken);
        response.EnsureDownloadSuccess();
        return (await response.Content.ReadAsStringAsync(Config.CancellationToken)).AsHtmlDoc();
    }

    private static (HtmlNode Panel, HtmlNode List, string Title) ReadSeriesPanel(HtmlDocument doc)
    {
        var list = doc.QuerySelector(".collection-work-list");
        var panel = list?.Ancestors().FirstOrDefault(node => node.GetAttributeValue("class", "").Split(' ').Contains("panel"));
        var title = panel?.QuerySelector("h1.panel-heading")?.GetText()?.Trim();
        if (list == null || panel == null || string.IsNullOrWhiteSpace(title))
            throw new InvalidDataException("Author.Today не вернул страницу цикла. Возможно, требуется вход или проверка браузера.");
        var match = Regex.Match(title, "^Цикл\\s+[«\"](?<title>.+)[»\"]$");
        return (panel, list, match.Success ? match.Groups["title"].Value : title);
    }

    private Uri NextSeriesPage(HtmlNode panel, Uri current, long id, ref int lastKnownPage)
    {
        var currentNumber = ReadPageNumber(current);
        var candidates = panel.QuerySelectorAll(".pagination a[href], .pager a[href]").Select(ValidatePage).ToArray();
        foreach (var candidate in candidates) lastKnownPage = Math.Max(lastKnownPage, ReadPageNumber(candidate));
        var explicitNext = panel.QuerySelector("a[rel=next][href]");
        if (explicitNext != null)
        {
            var next = ValidatePage(explicitNext);
            lastKnownPage = Math.Max(lastKnownPage, ReadPageNumber(next));
            if (ReadPageNumber(next) != currentNumber + 1)
                throw new InvalidDataException("Author.Today повторил или пропустил страницу цикла.");
            return next;
        }
        var consecutive = candidates.FirstOrDefault(next => ReadPageNumber(next) == currentNumber + 1);
        if (consecutive == null && lastKnownPage > currentNumber)
            throw new InvalidDataException("Author.Today пропустил следующую страницу цикла. Список неполный.");
        return consecutive;

        Uri ValidatePage(HtmlNode link)
        {
            if (!Uri.TryCreate(current, HtmlEntity.DeEntitize(link.GetAttributeValue("href", "")), out var next) ||
                !TrySeriesId(next, out var nextId) || nextId != id)
                throw new InvalidDataException("Author.Today вернул ссылку пагинации другого цикла или сайта.");
            return new Uri(AuthorSeriesUrl(id), "?page=" + ReadPageNumber(next).ToString(CultureInfo.InvariantCulture));
        }
    }

    private static int ReadPageNumber(Uri url)
    {
        var value = url.GetQueryParameter("page");
        if (value == null) return 1;
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var page) && page > 0) return page;
        throw new InvalidDataException("Author.Today вернул некорректный номер страницы цикла.");
    }

    private Uri AuthorSeriesUrl(long id) => new(SystemUrl, "/work/series/" + id.ToString(CultureInfo.InvariantCulture));

    private static bool ValidSeriesOrigin(Uri url) => url is { IsAbsoluteUri: true, IsDefaultPort: true } &&
        url.Scheme is "http" or "https" && string.IsNullOrEmpty(url.UserInfo) &&
        (url.IdnHost == "author.today" || url.IdnHost == "www.author.today");

    private static bool TrySeriesId(Uri url, out long id)
    {
        id = 0;
        if (!ValidSeriesOrigin(url)) return false;
        var path = url.AbsolutePath.Trim('/').Split('/');
        return path.Length == 3 && path[0] == "work" && path[1] == "series" &&
            long.TryParse(path[2], NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
    }

    private static bool TrySeriesBookId(Uri url, out long id)
    {
        id = 0;
        if (!ValidSeriesOrigin(url)) return false;
        var path = url.AbsolutePath.Trim('/').Split('/');
        return path.Length == 2 && path[0] == "work" &&
            long.TryParse(path[1], NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
    }

    private bool TryListedBookUrl(Uri url, out Uri canonical, out string unsupported)
    {
        canonical = null;
        unsupported = null;
        if (TrySeriesBookId(url, out var id))
        {
            canonical = new Uri(SystemUrl, "/work/" + id.ToString(CultureInfo.InvariantCulture));
            return true;
        }
        if (!ValidSeriesOrigin(url)) return false;
        var path = url.AbsolutePath.Trim('/').Split('/');
        if (path.Length != 2 || path[0] != "audiobook" || !long.TryParse(path[1], NumberStyles.None,
                CultureInfo.InvariantCulture, out id) || id <= 0) return false;
        canonical = new Uri(SystemUrl, "/audiobook/" + id.ToString(CultureInfo.InvariantCulture));
        unsupported = "Скачивание аудиокниг Author.Today в этом режиме не поддерживается.";
        return true;
    }
}
