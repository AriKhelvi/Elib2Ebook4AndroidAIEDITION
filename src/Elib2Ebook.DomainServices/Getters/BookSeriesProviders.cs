using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;

namespace Elib2Ebook.DomainServices.Getters;

/// <summary>Явные адаптеры каталогов. Совпадение имени книги или список автора не считаются серией.</summary>
public static class BookSeriesProviders
{
    public static IBookSeriesProvider Create(GetterBase getter, BookGetterConfig config)
    {
        if (getter is IBookSeriesProvider provider) return provider;
        var host = getter.GetType().FullName switch
        {
            "Elib2Ebook.ExternalServices.BookRiver.BookriverGetter" => "bookriver.ru",
            "Elib2Ebook.ExternalServices.Litgorod.LitgorodGetter" => "litgorod.ru",
            "Elib2Ebook.ExternalServices.TopLiba.Getters.TopLibaGetter" => "topliba.com",
            "Elib2Ebook.ExternalServices.LitLife.LitLifeGetter" => "litlife.club",
            "Elib2Ebook.ExternalServices.Readli.ReadliGetter" => "readli.net",
            _ => null
        };
        return host == null ? AdditionalHtmlBookSeriesProvider.Create(getter, config) : new HtmlBookSeriesProvider(config, host);
    }
}

internal sealed class HtmlBookSeriesProvider(BookGetterConfig config, string host) : IBookSeriesProvider
{
    private Uri Origin => new("https://" + host);
    private string SeriesPattern => host switch
    {
        "bookriver.ru" => @"^/series/[a-zA-Z0-9_-]+/[a-zA-Z0-9_-]+/?$",
        "litgorod.ru" => @"^/@[1-9][0-9]*/cycle/[1-9][0-9]*/?$",
        "litlife.club" => @"^/sequences/[1-9][0-9]*/?$",
        "readli.net" => @"^/serie/[1-9][0-9]*(?:/page/[1-9][0-9]*)?/?$",
        _ => @"^/series/[1-9][0-9]*/?$"
    };
    private string BookPattern => host switch
    {
        "bookriver.ru" => @"^/book/[a-zA-Z0-9_-]+/?$",
        "litgorod.ru" => @"^/books/view/[1-9][0-9]*/?$",
        "readli.net" => @"^/[a-zA-Z0-9_-]+/?$",
        _ => @"^/books/[1-9][0-9]*/?$"
    };
    private bool Safe(Uri url) => url is { IsAbsoluteUri: true, IsDefaultPort: true } &&
        url.UserInfo.Length == 0 && url.Scheme is "http" or "https" &&
        (url.IdnHost.Equals(host, StringComparison.OrdinalIgnoreCase) || url.IdnHost.Equals("www." + host, StringComparison.OrdinalIgnoreCase));
    public bool IsSeriesUrl(Uri url) => Safe(url) && Regex.IsMatch(url.AbsolutePath, SeriesPattern);
    public bool CanGetSeries(Uri url) => IsSeriesUrl(url) || Safe(url) && Regex.IsMatch(url.AbsolutePath, BookPattern);
    private Uri Canonical(Uri url)
    {
        var path = url.AbsolutePath.TrimEnd('/');
        if (host == "readli.net") path = Regex.Replace(path, @"/page/[0-9]+$", "") + "/";
        return new Uri(Origin, path);
    }
    private Uri Link(HtmlNode node, Uri page)
    {
        if (node == null || !Uri.TryCreate(page, HtmlEntity.DeEntitize(node.GetAttributeValue("href", "")), out var url) || !Safe(url))
            throw Broken("некорректная ссылка в составе серии");
        return url;
    }
    private static string Text(HtmlNode node) => Regex.Replace(HtmlEntity.DeEntitize(node?.InnerText ?? ""), @"\s+", " ").Trim();
    private InvalidDataException Broken(string detail) => new($"{host}: {detail}. Полный список серии не подтверждён.");

    public async Task<IReadOnlyList<BookSeriesLink>> FindSeriesAsync(Uri bookOrSeriesUrl)
    {
        config.CancellationToken.ThrowIfCancellationRequested();
        if (!CanGetSeries(bookOrSeriesUrl)) throw new ArgumentException("Укажите книгу или серию поддерживаемого сайта.");
        var url = Canonical(bookOrSeriesUrl);
        var doc = await ReadAsync(url);
        if (IsSeriesUrl(url)) return [new BookSeriesLink(url, ParsePage(doc, url).Title)];
        var rootSelector = host switch
        {
            "bookriver.ru" => "body",
            "litgorod.ru" => ".b-book_item__content",
            "topliba.com" => ".book-details",
            "litlife.club" => "main",
            _ => ".book-info"
        };
        var root = doc.QuerySelector(rootSelector);
        if (root == null || host == "bookriver.ru" && doc.QuerySelector("h1[itemprop='name']") == null)
            throw Broken("сайт не вернул карточку книги");
        var selector = host switch
        {
            "bookriver.ru" => "[class*='BookCycle__SCBookCycle'] a[href^='/series/']",
            "litgorod.ru" => ".b-book_item__cycle a",
            "topliba.com" => ".book-series a",
            "litlife.club" => ".card-body a.sequence",
            _ => "a.book-info__link[href^='/serie/']"
        };
        var result = new Dictionary<string, BookSeriesLink>(StringComparer.Ordinal);
        foreach (var node in root.QuerySelectorAll(selector))
        {
            var link = Link(node, url);
            if (!IsSeriesUrl(link) || Text(node).Length == 0) throw Broken("не распознана ссылка на цикл");
            link = Canonical(link);
            result.TryAdd(link.AbsoluteUri, new BookSeriesLink(link, Text(node)));
            if (result.Count > BookSeriesLimits.MaximumSeries) throw Broken("превышен предел числа серий");
        }
        return result.Values.ToArray();
    }

    public async Task<BookSeries> GetSeriesAsync(Uri seriesUrl)
    {
        if (!IsSeriesUrl(seriesUrl)) throw new ArgumentException("Укажите ссылку на серию.");
        var canonical = Canonical(seriesUrl);
        var next = canonical;
        var pageNumber = 1;
        var lastKnownPage = 1;
        var seenPages = new HashSet<string>(StringComparer.Ordinal);
        var seenBooks = new HashSet<string>(StringComparer.Ordinal);
        var books = new List<SeriesBook>();
        string title = null;
        int? expectedCount = null;
        while (next != null)
        {
            config.CancellationToken.ThrowIfCancellationRequested();
            if (seenPages.Count >= BookSeriesLimits.MaximumPages || !seenPages.Add(next.AbsoluteUri))
                throw Broken("страницы повторяются или превышен предел обхода");
            var doc = await ReadAsync(next);
            var page = ParsePage(doc, canonical);
            if (title != null && page.Title != title) throw Broken("сайт вернул другую серию");
            title = page.Title;
            if (expectedCount != null && page.Count != expectedCount) throw Broken("состав серии изменился во время чтения");
            expectedCount = page.Count;
            var before = books.Count;
            foreach (var book in page.Books)
            {
                if (!seenBooks.Add(book.Url.AbsoluteUri)) throw Broken("книга повторяется в списке или на разных страницах");
                books.Add(book);
                if (books.Count > BookSeriesLimits.MaximumBooks) throw Broken("серия превышает предел в 1000 книг");
            }
            if (books.Count == before) throw Broken("страница не содержит новых книг");
            next = NextPage(doc, canonical, pageNumber++, ref lastKnownPage);
        }
        if (expectedCount is { } count && count != books.Count) throw Broken("число книг не совпадает с заявленным размером серии");
        var unnumbered = books.Any(book => Number(book.NumberLabel) == null);
        var hasNumbers = books.Any(book => Number(book.NumberLabel) != null);
        if (hasNumbers) books = books.OrderBy(book => !Number(book.NumberLabel).HasValue)
            .ThenBy(book => Number(book.NumberLabel)).ToList();
        return new BookSeries(new BookSeriesLink(canonical, title), books, true)
        {
            ExpectedCount = expectedCount,
            Warnings = unnumbered
                ? [hasNumbers ? "У части книг сайт не указал номер: они показаны в конце в порядке сайта." : "Сайт не указал номера частей. Сохранён порядок списка серии на сайте."] : []
        };
    }

    private sealed record Page(string Title, List<SeriesBook> Books, int? Count = null);
    private Page ParsePage(HtmlDocument doc, Uri canonical)
    {
        if (host == "bookriver.ru") return ParseBookRiver(doc, canonical);
        var titleNode = doc.QuerySelector(host == "litlife.club" ? "h2.h5" : host == "readli.net" ? "h1.genre-category__title" : "h1");
        var title = Text(titleNode);
        if (title.Length == 0) throw Broken("не найдено название серии");
        // Разбираем только основной каталог серии. Рекомендации за его пределами
        // не участвуют; непонятную карточку внутри нельзя молча потерять.
        var containerSelector = host switch
        {
            "litgorod.ru" => "main .b-book_list",
            "topliba.com" => ".container.main .row.grid",
            "litlife.club" => "main .sequence #books table.table",
            _ => ".genres__left .authors__list_type-1"
        };
        var containers = doc.QuerySelectorAll(containerSelector).ToArray();
        if (containers.Length != 1) throw Broken("не найден однозначный основной список серии");
        var container = containers[0];
        var selector = host switch
        {
            "litgorod.ru" => "ul > li",
            "topliba.com" => ".book-item",
            "litlife.club" => "tbody > tr",
            _ => "li"
        };
        var books = new List<SeriesBook>();
        foreach (var row in container.QuerySelectorAll(selector).Where(row => host switch
                 {
                     "litgorod.ru" => row.ParentNode?.ParentNode == container,
                     "litlife.club" => row.ParentNode?.ParentNode == container,
                     "readli.net" => row.ParentNode == container,
                     _ => true
                 }))
        {
            var linkSelector = host switch
            {
                "litgorod.ru" => ".b-book_item__name a",
                "topliba.com" => "a.book-title",
                "litlife.club" => "h3 a",
                _ => ".book__title a.book__link"
            };
            var anchor = row.QuerySelector(linkSelector);
            if (anchor == null) throw Broken("не распознана карточка книги в основном списке серии");
            HtmlNode membership = null;
            if (host != "litlife.club")
            {
                var memberSelector = host switch
                {
                    "litgorod.ru" => ".b-book_item__cycle a",
                    "topliba.com" => ".book-series a",
                    _ => "a.book-info__link[href*='/serie/']"
                };
                membership = row.QuerySelectorAll(memberSelector).FirstOrDefault(node =>
                    Uri.TryCreate(canonical, HtmlEntity.DeEntitize(node.GetAttributeValue("href", "")), out var url) &&
                    IsSeriesUrl(url) && Canonical(url) == canonical);
                if (membership == null) throw Broken("книга в основном списке не подтвердила принадлежность выбранной серии");
            }
            var url = Link(anchor, canonical);
            if (!Regex.IsMatch(url.AbsolutePath, BookPattern) || IsSeriesUrl(url) || Text(anchor).Length == 0)
                throw Broken("не распознана книга в составе серии");
            string number = null;
            if (host == "litlife.club") number = Text(row.QuerySelector("td"));
            if (host is "topliba.com" or "readli.net")
            {
                var numberText = host == "readli.net" ? Text(membership) : TextAfterSeriesLink(membership);
                var match = Regex.Match(numberText, @"#\s*(\d+(?:[.,]\d+)?)\b");
                if (match.Success) number = match.Groups[1].Value;
            }
            var authorSelector = host switch
            {
                "litgorod.ru" => ".b-book_item__author",
                "topliba.com" => "a.book-author",
                "litlife.club" => "a.author",
                _ => "a[href*='/avtor/']"
            };
            books.Add(new SeriesBook(Canonical(url), Text(anchor)) { NumberLabel = number, Author = Text(row.QuerySelector(authorSelector)) });
        }
        if (books.Count == 0) throw Broken("не найдены книги выбранной серии");
        return new Page(title, books);
    }

    private static string TextAfterSeriesLink(HtmlNode link)
    {
        // TopLiba помещает несколько серий в один div: «A» (#3), «B» (#12).
        // Номер относится только к ссылке перед ним, а не ко всему родителю.
        var parts = new List<string>();
        for (var node = link.NextSibling; node != null; node = node.NextSibling)
        {
            if (node.Name == "a" || node.Descendants("a").Any()) break;
            parts.Add(Text(node));
        }
        return string.Join(" ", parts);
    }

    private Page ParseBookRiver(HtmlDocument doc, Uri url)
    {
        try
        {
            var script = doc.QuerySelector("script#__NEXT_DATA__") ?? throw Broken("не найден состав серии BookRiver");
            using var json = JsonDocument.Parse(script.InnerText);
            var cycle = json.RootElement.GetProperty("props").GetProperty("pageProps").GetProperty("state").GetProperty("cycle").GetProperty("currentCycle");
            var id = cycle.GetProperty("id").GetInt64();
            var slug = cycle.GetProperty("slug").GetString();
            var title = cycle.GetProperty("name").GetString();
            var count = cycle.GetProperty("numbersOfBooks").GetInt32();
            if (url.Segments.Last().Trim('/') != slug || string.IsNullOrWhiteSpace(title) || count < 1)
                throw Broken("BookRiver вернул другую или пустую серию");
            var books = new List<SeriesBook>();
            foreach (var item in cycle.GetProperty("books").EnumerateArray())
            {
                var member = item.GetProperty("cycle");
                if (member.GetProperty("id").GetInt64() != id) throw Broken("BookRiver вернул книгу из другого цикла");
                var bookSlug = item.GetProperty("slug").GetString();
                if (bookSlug == null || !Regex.IsMatch(bookSlug, @"^[a-zA-Z0-9_-]+$")) throw Broken("некорректный адрес книги BookRiver");
                var bookTitle = item.GetProperty("name").GetString();
                if (string.IsNullOrWhiteSpace(bookTitle)) throw Broken("не указано название книги BookRiver");
                var number = member.TryGetProperty("numInCycle", out var n) && n.ValueKind != JsonValueKind.Null ? n.ToString() : null;
                var authors = item.TryGetProperty("authors", out var a) && a.ValueKind == JsonValueKind.Array
                    ? string.Join(", ", a.EnumerateArray().Select(author => author.GetProperty("name").GetString())) : null;
                books.Add(new SeriesBook(new Uri(Origin, "/book/" + bookSlug), bookTitle) { NumberLabel = number, Author = authors });
            }
            return new Page(title, books, count);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        {
            throw new InvalidDataException("BookRiver: не удалось прочитать полный состав серии.", ex);
        }
    }

    private Uri NextPage(HtmlDocument doc, Uri canonical, int current, ref int lastKnownPage)
    {
        var candidates = new List<Uri>();
        foreach (var node in doc.QuerySelectorAll(".pagination a[href], a[rel='next']"))
        {
            if (node.ParentNode?.GetAttributeValue("class", "").Split(' ').Contains("disabled") == true) continue;
            var target = Link(node, canonical);
            if (!IsSeriesUrl(target) || Canonical(target) != canonical) throw Broken("пагинация ведёт за пределы серии");
            int page;
            if (host == "readli.net")
            {
                var match = Regex.Match(target.AbsolutePath, @"/page/([0-9]+)/?$");
                page = match.Success && int.TryParse(match.Groups[1].Value, out var value) ? value : 1;
            }
            else
            {
                var raw = HttpUtility.ParseQueryString(target.Query)["page"];
                page = raw == null ? 1 : int.TryParse(raw, out var value) ? value : 0;
            }
            var explicitNext = node.GetAttributeValue("rel", "").Split(' ').Contains("next") || Text(node) is ">" or "»" or "›" or "Далее";
            if (page < 1 || explicitNext && page != current + 1) throw Broken("некорректный переход на следующую страницу");
            lastKnownPage = Math.Max(lastKnownPage, page);
            if (page == current + 1)
                candidates.Add(host == "readli.net" ? new Uri(canonical, "page/" + page + "/") : new Uri(canonical.AbsoluteUri + "?page=" + page));
        }
        if (lastKnownPage > current && candidates.Count == 0) throw Broken("в списке пропущена следующая страница");
        return candidates.FirstOrDefault();
    }

    private async Task<HtmlDocument> ReadAsync(Uri url)
    {
        config.CancellationToken.ThrowIfCancellationRequested();
        using var response = await config.Client.SendWithTriesAsync(() => new HttpRequestMessage(HttpMethod.Get, url), cancellationToken: config.CancellationToken);
        response.EnsureDownloadSuccess();
        if (response.RequestMessage?.RequestUri is { } final &&
            (!Safe(final) || Canonical(final) != Canonical(url))) throw Broken("сайт перенаправил запрос со страницы книги или серии");
        var html = await response.Content.ReadAsStringAsync(config.CancellationToken);
        if (html.Length > 4 * 1024 * 1024) throw Broken("страница слишком велика");
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        return doc;
    }
    private static decimal? Number(string value) => decimal.TryParse(value?.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
        CultureInfo.InvariantCulture, out var number) && number >= 0 ? number : null;
}
