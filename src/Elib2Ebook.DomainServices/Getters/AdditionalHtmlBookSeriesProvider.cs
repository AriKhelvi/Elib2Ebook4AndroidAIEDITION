using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;

namespace Elib2Ebook.DomainServices.Getters;

/// <summary>Публичные списки серий с подтверждённой структурой страницы, без чтения глав и авторизации.</summary>
public sealed class AdditionalHtmlBookSeriesProvider : IBookSeriesProvider
{
    private readonly BookGetterConfig _config;
    private readonly string _host;
    private AdditionalHtmlBookSeriesProvider(BookGetterConfig config, string host) { _config = config; _host = host; }
    public static IBookSeriesProvider Create(GetterBase getter, BookGetterConfig config)
    {
        var host = getter.GetType().FullName switch
        {
            "Elib2Ebook.ExternalServices.Fb2Top.Getters.Fb2TopGetter" => "fb2.top",
            "Elib2Ebook.ExternalServices.Fb2Top.Getters.LadyLibGetter" => "ladylib.top",
            "Elib2Ebook.ExternalServices.Prodaman.ProdamanGetter" => "prodaman.ru",
            "Elib2Ebook.ExternalServices.Litmarket.LitmarketGetter" => "litmarket.ru",
            _ => null
        };
        return host == null ? null : new AdditionalHtmlBookSeriesProvider(config, host);
    }

    private Uri Origin => new("https://" + _host);
    private bool Safe(Uri url) => url is { IsAbsoluteUri: true, IsDefaultPort: true } &&
        url.UserInfo.Length == 0 && url.Scheme is "https" or "http" &&
        (_host.Equals(url.IdnHost, StringComparison.OrdinalIgnoreCase) || ("www." + _host).Equals(url.IdnHost, StringComparison.OrdinalIgnoreCase));
    private string SeriesPattern => _host switch
    {
        "prodaman.ru" => @"^/[^/]+/series/[^/]+/?$",
        "litmarket.ru" => @"^/[a-zA-Z0-9_-]+-p[1-9][0-9]*/cycles/[a-zA-Z0-9_-]+/?$",
        _ => @"^/series/[1-9][0-9]*/?$"
    };
    private string BookPattern => _host switch
    {
        "prodaman.ru" => @"^/[^/]+/books/[^/]+/?$",
        "litmarket.ru" => @"^/books/[a-zA-Z0-9_-]+/?$",
        _ => @"^/[^/]+-[1-9][0-9]*/?$"
    };
    public bool IsSeriesUrl(Uri url) => Safe(url) && Regex.IsMatch(url.AbsolutePath, SeriesPattern);
    public bool CanGetSeries(Uri url) => IsSeriesUrl(url) || Safe(url) && Regex.IsMatch(url.AbsolutePath, BookPattern);
    private Uri Canonical(Uri url) => new(Origin, url.AbsolutePath.TrimEnd('/'));
    private static string Text(HtmlNode node) => HtmlEntity.DeEntitize(node?.InnerText ?? "").Trim();
    private static InvalidDataException Broken(string reason) => new("Не удалось подтвердить полный список серии: " + reason + ".");

    public async Task<IReadOnlyList<BookSeriesLink>> FindSeriesAsync(Uri bookOrSeriesUrl)
    {
        _config.CancellationToken.ThrowIfCancellationRequested();
        if (!CanGetSeries(bookOrSeriesUrl)) throw new ArgumentException("Укажите поддерживаемую книгу или серию.");
        if (IsSeriesUrl(bookOrSeriesUrl)) return [new(Canonical(bookOrSeriesUrl), "Серия")];
        var url = Canonical(bookOrSeriesUrl);
        var doc = await ReadAsync(url);
        var bookRoot = ValidateBookPage(doc, url);
        var selector = _host switch
        {
            "prodaman.ru" => "p.blog-info a[href*='/series/']",
            "litmarket.ru" => "div.card-cycle a[href]",
            _ => ".info-row a[href^='/series/']"
        };
        var links = new Dictionary<string, BookSeriesLink>(StringComparer.Ordinal);
        foreach (var node in bookRoot.QuerySelectorAll(selector))
        {
            _config.CancellationToken.ThrowIfCancellationRequested();
            var link = Resolve(node.GetAttributeValue("href", ""), url);
            if (!IsSeriesUrl(link)) throw Broken("карточка содержит некорректную ссылку цикла");
            var name = Text(node.QuerySelector("[itemprop=name]") ?? node);
            if (string.IsNullOrWhiteSpace(name)) throw Broken("у ссылки цикла нет названия");
            links.TryAdd(link.AbsoluteUri, new(link, name));
            if (links.Count > BookSeriesLimits.MaximumSeries) throw Broken("слишком много циклов");
        }
        return links.Values.ToArray();
    }

    private HtmlNode ValidateBookPage(HtmlDocument doc, Uri url)
    {
        // Login/CAPTCHA/ошибка с HTTP 200 не означают, что у книги нет серий.
        var canonicalLinks = doc.DocumentNode.QuerySelectorAll("link[rel=canonical]");
        if (canonicalLinks.Count != 1 || Resolve(canonicalLinks[0].GetAttributeValue("href", ""), url) != url)
            throw Broken("страница не подтверждает адрес запрошенной книги");
        var selector = _host switch
        {
            "prodaman.ru" => ".sam-center",
            "litmarket.ru" => "article.book-full-card[data-book-id]",
            _ => ".book-info-body"
        };
        var roots = doc.DocumentNode.QuerySelectorAll(selector);
        if (roots.Count != 1)
            throw Broken("вместо карточки книги получена другая страница");
        var heading = roots[0].QuerySelector("h1[itemprop=name]");
        if (heading == null && _host == "ladylib.top")
        {
            // У LadyLib заголовок вынесен в соседнюю колонку того же schema.org/Book.
            // Глобальный h1 брать нельзя: им может оказаться заголовок страницы входа.
            var bookScope = roots[0].Ancestors().FirstOrDefault(node =>
                (node.GetAttributeValue("itemtype", "") is "http://schema.org/Book" or "https://schema.org/Book") &&
                node.GetAttributeValue("class", "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("main-container"));
            heading = bookScope?.QuerySelector("h1.book-title[itemprop=name]");
        }
        if (string.IsNullOrWhiteSpace(Text(heading))) throw Broken("вместо карточки книги получена другая страница");
        if (_host == "litmarket.ru" && (!long.TryParse(roots[0].GetAttributeValue("data-book-id", ""), out var id) || id <= 0))
            throw Broken("нет идентификатора книги Литмаркет");
        return roots[0];
    }

    public async Task<BookSeries> GetSeriesAsync(Uri seriesUrl)
    {
        if (!IsSeriesUrl(seriesUrl)) throw new ArgumentException("Укажите страницу конкретной серии.");
        var url = Canonical(seriesUrl);
        var doc = await ReadAsync(url);
        return _host switch
        {
            "prodaman.ru" => ParseProdaman(doc, url),
            "litmarket.ru" => ParseLitmarket(doc, url),
            _ => ParseFb2(doc, url)
        };
    }

    private BookSeries ParseFb2(HtmlDocument doc, Uri url)
    {
        var containers = doc.DocumentNode.QuerySelectorAll("div.borderfull")
            .Where(node => node.QuerySelector("h1") != null && node.SelectSingleNode("./ul") != null).ToArray();
        if (containers.Length != 1) throw Broken("не найден единственный список книг");
        var container = containers[0];
        RejectUnknownPagination(doc.DocumentNode);
        var heading = Text(container.QuerySelector("h1"));
        if (!heading.StartsWith("Серия книг", StringComparison.OrdinalIgnoreCase)) throw Broken("страница не подтверждает серию");
        var lists = container.SelectNodes("./ul");
        if (lists?.Count != 1) throw Broken("неоднозначный список серии");
        var rows = lists[0].ChildNodes.Where(node => node.NodeType == HtmlNodeType.Element).ToArray();
        if (rows.Length == 0 || rows.Any(row => row.Name != "li")) throw Broken("изменился формат строк списка");
        var books = new List<SeriesBook>();
        foreach (var item in rows)
        {
            var anchors = item.SelectNodes("./a[@href]");
            if (anchors?.Count != 1) throw Broken("неоднозначная запись книги");
            var a = anchors[0];
            var target = BookLink(a.GetAttributeValue("href", ""), url);
            var title = Text(a);
            if (title.Length == 0) throw Broken("нет названия книги");
            var afterLink = new StringBuilder();
            for (var node = a.NextSibling; node != null; node = node.NextSibling) afterLink.Append(Text(node));
            var author = Regex.Replace(afterLink.ToString().Trim().TrimStart('-').Trim(), @"\s*\([0-9]{4}\)\s*$", "");
            books.Add(new(target, title) { Author = author.Length == 0 ? null : author });
        }
        var titleText = heading["Серия книг".Length..].Trim().Trim('«', '»', '"');
        return Complete(url, titleText, books, expected: null, warnUnnumbered: true);
    }

    private BookSeries ParseProdaman(HtmlDocument doc, Uri url)
    {
        var center = doc.DocumentNode.QuerySelector(".sam-center");
        var panels = center?.QuerySelectorAll(".sam-panel-form")
            .Where(panel => panel.QuerySelector("p.navigation-bar") != null).ToArray();
        if (panels?.Length != 1) throw Broken("не найден блок конкретного цикла");
        var panel = panels[0];
        RejectUnknownPagination(center);
        var heading = Text(doc.DocumentNode.QuerySelector("h1"));
        var marker = heading.IndexOf("» Циклы »", StringComparison.Ordinal);
        if (marker < 0) throw Broken("страница не является конкретным циклом");
        var title = heading[(marker + "» Циклы »".Length)..].Trim();
        var books = new List<SeriesBook>();
        var rows = panel.QuerySelectorAll(".ui-single-block-a.ui-table-grid");
        if (rows.Count == 0) throw Broken("не найдены строки списка цикла");
        var cards = panel.QuerySelectorAll(".basic-products-list-item");
        if (cards.Count != rows.Count) throw Broken("количество карточек не совпадает с количеством строк");
        foreach (var row in rows)
        {
            _config.CancellationToken.ThrowIfCancellationRequested();
            var children = row.ChildNodes.Where(node => node.NodeType == HtmlNodeType.Element).ToArray();
            if (children.Length != 1 || !children[0].GetAttributeValue("class", "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("basic-products-list-item"))
                throw Broken("изменился формат строки цикла");
            var item = children[0];
            var memberships = item.QuerySelectorAll("p.blog-info a[href*='/series/']")
                .Select(a => Resolve(a.GetAttributeValue("href", ""), url)).ToArray();
            // Соседние циклы находятся в navigation-bar, реклама — вне панели списка.
            // Чужая или повреждённая карточка внутри списка не должна молча уменьшить результат.
            if (!memberships.Contains(url)) throw Broken("книга не подтверждает принадлежность циклу");
            var a = item.QuerySelector("p.blog-title a[href]");
            var name = Text(a);
            if (a == null || name.Length == 0) throw Broken("нет ссылки или названия книги");
            var author = Text(item.QuerySelector("p.under-title strong a"));
            books.Add(new(BookLink(a.GetAttributeValue("href", ""), url), name) { Author = author });
        }
        if (books.Count == 0) throw Broken("цикл не содержит подтверждённых книг");
        return Complete(url, title, books, expected: null, warnUnnumbered: true);
    }

    private BookSeries ParseLitmarket(HtmlDocument doc, Uri url)
    {
        var slot = doc.DocumentNode.QuerySelector("#react-cycle-content[cycle-id]");
        if (!int.TryParse(slot?.GetAttributeValue("cycle-id", ""), out var cycleId) || cycleId <= 0)
            throw Broken("нет идентификатора цикла");
        var script = doc.DocumentNode.QuerySelectorAll("script").FirstOrDefault(node =>
            Regex.IsMatch(node.InnerText, @"window\.__INITIAL_DATA__\s*="));
        if (script == null) throw Broken("нет данных цикла");
        try
        {
            var match = Regex.Match(script.InnerText, @"window\.__INITIAL_DATA__\s*=\s*");
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(script.InnerText[(match.Index + match.Length)..]));
            using var json = JsonDocument.ParseValue(ref reader);
            var data = json.RootElement;
            if (data.GetProperty("id").GetInt32() != cycleId) throw Broken("данные относятся к другому циклу");
            var title = data.GetProperty("name").GetString();
            var count = data.GetProperty("count_books").GetInt32();
            var entries = data.GetProperty("books");
            if (entries.ValueKind != JsonValueKind.Array || count < 0 || count > BookSeriesLimits.MaximumBooks || entries.GetArrayLength() != count)
                throw Broken("не совпадает количество книг цикла");
            var owner = data.TryGetProperty("owner", out var ownerNode) && ownerNode.TryGetProperty("name", out var authorNode)
                ? authorNode.GetString() : null;
            var numbered = new List<(SeriesBook Book, decimal? Number)>();
            foreach (var entry in entries.EnumerateArray())
            {
                _config.CancellationToken.ThrowIfCancellationRequested();
                var name = entry.GetProperty("name").GetString();
                if (string.IsNullOrWhiteSpace(name)) throw Broken("нет названия книги цикла");
                var target = BookLink(entry.GetProperty("url").GetString(), url);
                var raw = entry.TryGetProperty("position", out var position) ? position.ToString() : null;
                var number = decimal.TryParse(raw, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) && value >= 0
                    ? (decimal?)value : null;
                numbered.Add((new(target, name) { Author = owner, NumberLabel = number?.ToString(CultureInfo.InvariantCulture) }, number));
            }
            var books = numbered.OrderBy(item => item.Number.HasValue ? 0 : 1).ThenBy(item => item.Number).Select(item => item.Book).ToList();
            return Complete(url, title, books, count, numbered.Any(item => !item.Number.HasValue));
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        {
            throw new InvalidDataException("Не удалось подтвердить полный список серии Литмаркет: некорректные данные цикла.", error);
        }
    }

    private BookSeries Complete(Uri url, string title, IReadOnlyList<SeriesBook> books, int? expected, bool warnUnnumbered)
    {
        if (string.IsNullOrWhiteSpace(title) || books.Count > BookSeriesLimits.MaximumBooks ||
            books.Select(book => book.Url.AbsoluteUri).Distinct(StringComparer.Ordinal).Count() != books.Count)
            throw Broken("пустое название, повторяющиеся книги или превышен лимит");
        return new(new(url, title), books, true)
        {
            ExpectedCount = expected,
            Warnings = warnUnnumbered && books.Count > 1
                ? ["Сайт не указал номера для всех книг. Для книг без номера сохранён порядок сайта; точное место в серии не подтверждено."] : []
        };
    }

    private Uri Resolve(string href, Uri page)
    {
        if (string.IsNullOrWhiteSpace(href) || !Uri.TryCreate(page, HtmlEntity.DeEntitize(href), out var target) ||
            !Safe(target) || target.Scheme != "https") throw Broken("небезопасная ссылка");
        return Canonical(target);
    }
    private Uri BookLink(string href, Uri page)
    {
        var target = Resolve(href, page);
        if (!CanGetSeries(target) || IsSeriesUrl(target)) throw Broken("некорректная ссылка на книгу");
        return target;
    }
    private static void RejectUnknownPagination(HtmlNode container)
    {
        // Эти подтверждённые шаблоны отдают весь список. Не угадываем неизвестный механизм догрузки.
        if (container.QuerySelectorAll(".pagination a[href], .pager a[href], .pages a[href], [rel=next], [data-next-page], [data-next-url]").Count > 0)
            throw Broken("сайт требует неподтверждённую догрузку страниц");
        foreach (var link in container.QuerySelectorAll("a[href]"))
        {
            var href = link.GetAttributeValue("href", "");
            if (Regex.IsMatch(href, @"(?:[?&](?:page|p|offset|start)=|/page/[0-9]+)", RegexOptions.IgnoreCase))
                throw Broken("обнаружена дополнительная страница списка");
        }
    }

    private async Task<HtmlDocument> ReadAsync(Uri url)
    {
        _config.CancellationToken.ThrowIfCancellationRequested();
        using var response = await _config.Client.SendWithTriesAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");
            request.Headers.TryAddWithoutValidation("Accept-Language", "ru-RU,ru;q=0.9");
            return request;
        }, cancellationToken: _config.CancellationToken);
        response.EnsureDownloadSuccess();
        if (response.RequestMessage?.RequestUri is { } final && (!Safe(final) || final.Scheme != "https" || Canonical(final) != url))
            throw Broken("сайт перенаправил запрос на другую страницу");
        var html = await response.Content.ReadAsStringAsync(_config.CancellationToken);
        if (html.Length > 4 * 1024 * 1024) throw Broken("слишком большая страница");
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        return doc;
    }
}
