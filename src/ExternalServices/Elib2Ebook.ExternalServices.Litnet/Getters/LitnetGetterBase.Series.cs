using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;

namespace Elib2Ebook.ExternalServices.Litnet.Getters;

public abstract partial class LitnetGetterBase
{
    // Проверено по публичным страницам 06.12.2026:
    // litnet.com/ru/book/v-obyatiyah-krasnoi-planety-b640815 → novels?sort=cycles&scroll-to=...
    // booknet.com/es/book/eres-mi-adiccion-b205760 → cycles?cycle_id=23337
    // booknet.ua/book/pokinuta-druzhina-b453844 → cycles?cycle_id=33639
    // Это каталоги ВСЕХ циклов автора: выбираем один блок, а не все ссылки страницы.
    private static readonly Regex SeriesBookPath = new(@"^/(?:[a-z]{2}/)?book/(?:[^/]+-b)?(?<id>[1-9][0-9]*)/?$", RegexOptions.CultureInvariant);
    private static readonly Regex SeriesAuthorPath = new(@"^/(?:[a-z]{2}/)?[^/]+-u[1-9][0-9]*/(?<view>novels|cycles)/?$", RegexOptions.CultureInvariant);
    private static readonly Regex LegacySeriesHeading = new(@"^(?<title>.+?)\s*\((?<count>[0-9]+)\s+(?:книг(?:а|и)?|книжок|libros?|books?)\)\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex SeriesCount = new(@"^(?<count>[0-9]+)\s+(?:книг(?:а|и)?|книжок|libros?|books?)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex SeriesPosition = new(@"^№?\s*(?<number>[0-9]+(?:[.,][0-9]+)?)$", RegexOptions.CultureInvariant);

    public bool CanGetSeries(Uri url) => IsPublicSeriesHost(url) &&
        (SeriesBookPath.IsMatch(url.AbsolutePath) || IsSeriesUrl(url));

    public bool IsSeriesUrl(Uri url)
    {
        if (!IsPublicSeriesHost(url)) return false;
        var path = SeriesAuthorPath.Match(url.AbsolutePath);
        if (!path.Success) return false;
        return path.Groups["view"].Value == "cycles" ||
               HttpUtility.ParseQueryString(url.Query)["sort"] == "cycles";
    }

    public async Task<IReadOnlyList<BookSeriesLink>> FindSeriesAsync(Uri bookOrSeriesUrl)
    {
        Config.CancellationToken.ThrowIfCancellationRequested();
        if (!CanGetSeries(bookOrSeriesUrl)) throw new ArgumentException("Нужна ссылка на книгу или циклы автора.", nameof(bookOrSeriesUrl));
        if (IsSeriesUrl(bookOrSeriesUrl))
        {
            var groups = await ReadPublicSeriesAsync(bookOrSeriesUrl);
            var selector = SeriesSelector(bookOrSeriesUrl);
            return SelectSeriesGroups(groups, selector).Select(group => group.Link).ToArray();
        }

        var url = CanonicalSeriesBookUrl(bookOrSeriesUrl);
        var document = await ReadPublicSeriesPageAsync(url);
        var canonical = document.QuerySelector("link[rel='canonical']")?.GetAttributeValue("href", "");
        if (!string.IsNullOrWhiteSpace(canonical) && Uri.TryCreate(url, canonical, out var canonicalUrl) && SeriesBookPath.IsMatch(canonicalUrl.AbsolutePath))
        {
            if (!IsPublicSeriesHost(canonicalUrl) || SeriesBookId(canonicalUrl) != SeriesBookId(url))
                throw new InvalidDataException("Сайт вернул карточку другой книги вместо запрошенной.");
        }
        else if (document.QuerySelector(".book-view-info-coll, .bn_book__main, .view-book-page-header-desktop") == null)
            throw new InvalidDataException("Страница книги не распознана. Не удалось проверить её цикл.");

        var links = new Dictionary<string, BookSeriesLink>(StringComparer.Ordinal);
        foreach (var anchor in document.QuerySelectorAll(".book-view-info-coll a[href*='sort=cycles']"))
            AddSeriesLink(anchor, SeriesText(anchor));
        foreach (var label in document.QuerySelectorAll("span.meta-name"))
        {
            if (SeriesText(label).TrimEnd(':').Trim() != "Цикл") continue;
            var anchor = label.ParentNode.QuerySelector("a[href*='sort=cycles']");
            if (anchor != null) AddSeriesLink(anchor, SeriesText(anchor));
        }
        foreach (var block in document.QuerySelectorAll(".bn_book__cycles-more"))
        {
            var anchor = block.QuerySelector("a[href*='/cycles']");
            if (anchor == null) continue;
            AddSeriesLink(anchor, BooknetSeriesName(block));
        }
        if (links.Count == 0 && document.QuerySelector(".view-book-page-header-desktop__cycle") != null)
        {
            // Angular показывает цикл в <p> без href. Явная ссылка того же компонента
            // находится в TransferState: book-page-main.data.card.cycle.link.
            // Не обходим весь JSON: там также есть чужие книги из рекомендаций.
            var stateNode = document.QuerySelector("script#ng-state[type='application/json']");
            if (stateNode != null)
            {
                try
                {
                    using var state = JsonDocument.Parse(stateNode.InnerText);
                    var card = SeriesStateObject(SeriesStateObject(SeriesStateObject(state.RootElement, "book-page-main"), "data"), "card");
                    var cardId = SeriesStateText(card, "id");
                    if (cardId != SeriesBookId(url) ||
                        !Uri.TryCreate(url, SeriesStateText(card, "link"), out var cardUrl) ||
                        !IsPublicSeriesHost(cardUrl) || SeriesBookId(cardUrl) != cardId)
                        throw new InvalidDataException("Сайт вернул данные цикла другой книги вместо запрошенной.");
                    var cycle = SeriesStateObject(card, "cycle");
                    AddSeriesHref(SeriesStateText(cycle, "link"), NormalizeSeriesText(SeriesStateText(cycle, "name")));
                }
                catch (JsonException)
                {
                    throw new InvalidDataException("Сайт вернул некорректные данные цикла книги.");
                }
            }
        }
        if (links.Count == 0 && document.QuerySelector(".view-book-page-header-desktop__cycle, .bn_book__cycles") != null)
            throw new NotSupportedException("На странице указан цикл, но сайт не предоставил распознаваемую ссылку на его полный состав.");
        return links.Values.ToArray();

        void AddSeriesLink(HtmlNode anchor, string title)
            => AddSeriesHref(WebUtility.HtmlDecode(anchor.GetAttributeValue("href", "")), title);

        void AddSeriesHref(string href, string title)
        {
            if (!Uri.TryCreate(url, href, out var target) ||
                !IsSeriesUrl(target) || SeriesSelector(target).Length == 0)
                throw new InvalidDataException("Сайт вернул некорректную ссылку на цикл.");
            if (string.IsNullOrWhiteSpace(title)) throw new InvalidDataException("Сайт не указал название цикла.");
            target = CanonicalSeriesUrl(target);
            links.TryAdd(target.AbsoluteUri, new BookSeriesLink(target, title));
            if (links.Count > BookSeriesLimits.MaximumSeries) throw new InvalidDataException("Сайт вернул слишком много циклов книги.");
        }
    }

    private static string BooknetSeriesName(HtmlNode block) =>
        SeriesText(block.QuerySelector(".bn_book__cycles-more-description")).Trim('“', '”', '«', '»', '"').Trim();

    // В карточке Booknet ссылка подписана «Серія (3 книги)». Название стоит рядом со ссылкой.
    private Seria ReadBooknetSeries(HtmlDocument document, Uri bookUrl, int? priority = null)
    {
        var bookId = SeriesBookId(bookUrl);
        if (bookId.Length == 0) return null;
        foreach (var group in document.QuerySelectorAll(".bn_book__cycles"))
        {
            var current = group.QuerySelector(".bn_book__cycles-item.current");
            var href = current?.QuerySelector("a.bn_book__cycles-item-link")?.GetAttributeValue("href", "");
            if (string.IsNullOrWhiteSpace(href) || !Uri.TryCreate(bookUrl, WebUtility.HtmlDecode(href), out var selected) ||
                !IsPublicSeriesHost(selected) || SeriesBookId(selected) != bookId) continue;
            var more = group.QuerySelector(".bn_book__cycles-more");
            var link = more?.QuerySelector("a[href*='/cycles']")?.GetAttributeValue("href", "");
            if (string.IsNullOrWhiteSpace(link) || !Uri.TryCreate(bookUrl, WebUtility.HtmlDecode(link), out var target) ||
                !IsSeriesUrl(target)) continue;
            var name = BooknetSeriesName(more);
            if (name.Length == 0) continue;
            string selector;
            try { selector = SeriesSelector(target); }
            catch (InvalidDataException) { continue; }
            if (selector.Length == 0) continue;
            var position = SeriesPosition.Match(SeriesText(current.QuerySelector(".bn_book__cycles-item-number")));
            return new Seria
            {
                Name = name,
                Url = CanonicalSeriesUrl(target, selector),
                Number = priority is > 0 ? priority.Value.ToString(CultureInfo.InvariantCulture) : position.Groups["number"].Value
            };
        }
        return null;
    }

    public async Task<BookSeries> GetSeriesAsync(Uri seriesUrl)
    {
        Config.CancellationToken.ThrowIfCancellationRequested();
        if (!IsSeriesUrl(seriesUrl)) throw new ArgumentException("Нужна ссылка на цикл автора.", nameof(seriesUrl));
        var selector = SeriesSelector(seriesUrl);
        if (selector.Length == 0) throw new ArgumentException("Выберите один цикл из списка автора.", nameof(seriesUrl));
        var group = SelectSeriesGroups(await ReadPublicSeriesAsync(seriesUrl), selector).Single();
        var warnings = new List<string>();
        var books = new List<SeriesBook>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in group.Items)
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            var anchor = item.QuerySelector(".book-title a[href], .bn_book-row__vert-item-title a[href]");
            var title = SeriesText(anchor);
            if (title.Length == 0 || !Uri.TryCreate(group.Link.Url, WebUtility.HtmlDecode(anchor?.GetAttributeValue("href", "")), out var target) ||
                !IsPublicSeriesHost(target))
                throw new InvalidDataException("В выбранном цикле обнаружена некорректная карточка книги.");
            var supported = SeriesBookPath.IsMatch(target.AbsolutePath);
            target = CanonicalSeriesBookUrl(target);
            var identity = supported ? SeriesBookId(target) : target.AbsoluteUri;
            if (!seen.Add(identity)) continue;
            if (books.Count >= BookSeriesLimits.MaximumBooks) throw new InvalidDataException("В цикле слишком много книг. Неполный список не будет предложен.");
            var author = SeriesText(item.QuerySelector("a.author, .bn_book-row__vert-item-author"));
            books.Add(new SeriesBook(target, title)
            {
                Author = author.Length == 0 ? group.Author : author,
                NumberLabel = SeriesText(item.QuerySelector(".priority_cycle, .bn_book-row__vert-item-counter")),
                UnsupportedReason = supported ? null : "Приложение пока не поддерживает этот тип издания."
            });
        }
        var positions = books.Select(book => ReadSeriesPosition(book.NumberLabel)).ToArray();
        if (positions.All(position => position.HasValue) && positions.Distinct().Count() == positions.Length)
            books = books.Select((book, index) => (Book: book, Position: positions[index].Value)).OrderBy(item => item.Position).Select(item => item.Book).ToList();
        else if (books.Count > 1)
            warnings.Add("Не у всех книг указан однозначный номер: сохранён порядок, в котором сайт показывает выбранный цикл.");
        var complete = books.Count == group.ExpectedCount;
        if (!complete) warnings.Add($"Сайт указывает {group.ExpectedCount} книг в цикле, получено {books.Count}. Полный состав не подтверждён.");
        return new BookSeries(group.Link, books, complete) { ExpectedCount = group.ExpectedCount, Warnings = warnings.ToArray() };
    }

    private async Task<List<PublicSeriesGroup>> ReadPublicSeriesAsync(Uri source)
    {
        var initial = CanonicalSeriesUrl(source);
        var pageUrl = initial;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var groups = new Dictionary<string, PublicSeriesGroup>(StringComparer.Ordinal);
        for (var pageNumber = 0; pageNumber < BookSeriesLimits.MaximumPages; pageNumber++)
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(pageUrl.AbsoluteUri)) throw new InvalidDataException("Сайт повторил страницу циклов. Полный состав не подтверждён.");
            var document = await ReadPublicSeriesPageAsync(pageUrl);
            foreach (var group in ParsePublicSeriesGroups(document, initial))
            {
                if (groups.TryGetValue(group.Selector, out var previous))
                {
                    if (previous.Link.Title != group.Link.Title || previous.ExpectedCount != group.ExpectedCount)
                        throw new InvalidDataException("Состав цикла изменился между страницами. Повторите поиск.");
                    previous.Items.AddRange(group.Items);
                }
                else groups.Add(group.Selector, group);
                if (groups.Count > BookSeriesLimits.MaximumSeries) throw new InvalidDataException("Сайт вернул слишком много циклов. Неполный список не будет предложен.");
            }
            var next = document.QuerySelector(".pagination a[rel='next'], .pagination li.next:not(.disabled) a[href], a[rel='next']");
            if (next == null)
            {
                if (groups.Count == 0) throw new InvalidDataException("Список циклов не распознан. Возможно, сайт изменил страницу или ограничил доступ.");
                return groups.Values.ToList();
            }
            if (!Uri.TryCreate(pageUrl, WebUtility.HtmlDecode(next.GetAttributeValue("href", "")), out var nextUrl) ||
                !IsSeriesUrl(nextUrl) || nextUrl.AbsolutePath.TrimEnd('/') != initial.AbsolutePath.TrimEnd('/') ||
                (SeriesSelector(nextUrl).Length > 0 && SeriesSelector(nextUrl) != SeriesSelector(initial)))
                throw new InvalidDataException("Сайт вернул ссылку на другую страницу вместо продолжения циклов автора.");
            pageUrl = new UriBuilder(nextUrl) { Scheme = "https", Host = SystemUrl.Host, Fragment = "", Port = -1 }.Uri;
        }
        throw new InvalidDataException("Превышено число страниц циклов. Неполный список не будет предложен.");
    }

    private IEnumerable<PublicSeriesGroup> ParsePublicSeriesGroups(HtmlDocument document, Uri source)
    {
        var localSelectors = new HashSet<string>(StringComparer.Ordinal);
        var author = SeriesText(document.QuerySelector(".bn_author-header__name"));
        foreach (var node in document.QuerySelectorAll(".bn_author__cycles-item"))
        {
            var match = Regex.Match(node.Id, @"^cycle-([1-9][0-9]*)$", RegexOptions.CultureInvariant);
            var title = SeriesText(node.QuerySelector(".bn_author__cycles-item-title"));
            var count = SeriesCount.Match(SeriesText(node.QuerySelector(".bn_author__cycles-item-counter")));
            if (!match.Success || title.Length == 0 || !count.Success) throw new InvalidDataException("Не удалось определить цикл и число его книг.");
            var selector = "id:" + match.Groups[1].Value;
            if (!localSelectors.Add(selector)) throw new InvalidDataException("На странице повторился идентификатор цикла.");
            yield return Group(selector, title, ParseSeriesCount(count.Groups["count"].Value),
                node.QuerySelectorAll(".bn_author__cycles-item-content .bn_book-row__vert-item").ToList(), author);
        }
        foreach (var heading in document.QuerySelectorAll("h3.pull-left"))
        {
            var container = heading.Ancestors("td").FirstOrDefault();
            if (container == null) continue;
            var count = LegacySeriesHeading.Match(SeriesText(heading));
            if (!count.Success) continue;
            var title = count.Groups["title"].Value.Trim();
            var selector = "name:" + title;
            if (!localSelectors.Add(selector)) throw new InvalidDataException("У автора несколько циклов с одинаковым названием; однозначный выбор невозможен.");
            yield return Group(selector, title, ParseSeriesCount(count.Groups["count"].Value), container.QuerySelectorAll(".book-item").ToList(), author);
        }

        PublicSeriesGroup Group(string selector, string title, int count, List<HtmlNode> items, string authorName)
        {
            if (items.Count > BookSeriesLimits.MaximumBooks) throw new InvalidDataException("Сайт вернул слишком много книг цикла.");
            return new PublicSeriesGroup(selector, new BookSeriesLink(CanonicalSeriesUrl(source, selector), title), count, items, authorName);
        }
    }

    private async Task<HtmlDocument> ReadPublicSeriesPageAsync(Uri url)
    {
        // Только публичный HTML. Не вызываем Authorize, Get/GetBook или методы чтения глав.
        using var request = new HttpRequestMessage(HttpMethod.Get, new UriBuilder(url) { Fragment = "" }.Uri);
        using var response = await Config.Client.SendAsync(request, Config.CancellationToken);
        response.EnsureDownloadSuccess();
        var finalUrl = response.RequestMessage?.RequestUri ?? url;
        if (!IsPublicSeriesHost(finalUrl) || (!IsSeriesUrl(finalUrl) && !SeriesBookPath.IsMatch(finalUrl.AbsolutePath)))
            throw new InvalidDataException("Сайт перенаправил запрос на неизвестную страницу вместо книги или цикла.");
        if ((IsSeriesUrl(url) && finalUrl.AbsolutePath.TrimEnd('/') != url.AbsolutePath.TrimEnd('/')) ||
            (SeriesBookPath.IsMatch(url.AbsolutePath) && SeriesBookId(finalUrl) != SeriesBookId(url)))
            throw new InvalidDataException("Сайт перенаправил запрос на другую книгу или циклы другого автора.");
        return (await response.Content.ReadAsStringAsync(Config.CancellationToken)).AsHtmlDoc();
    }

    private bool IsPublicSeriesHost(Uri url) => url is { IsAbsoluteUri: true, IsDefaultPort: true } &&
        url.Scheme is "https" or "http" && url.UserInfo.Length == 0 && url.IdnHost.Equals(SystemUrl.IdnHost, StringComparison.OrdinalIgnoreCase);

    private Uri CanonicalSeriesBookUrl(Uri url) => new(SystemUrl, url.AbsolutePath.TrimEnd('/'));
    private static string SeriesBookId(Uri url) => SeriesBookPath.Match(url.AbsolutePath).Groups["id"].Value;

    private static string SeriesSelector(Uri url)
    {
        var query = HttpUtility.ParseQueryString(url.Query);
        var id = query["cycle_id"];
        if (id == null && url.Fragment.Length > 0 && Regex.IsMatch(url.Fragment, @"^#cycle-[1-9][0-9]*$", RegexOptions.CultureInvariant))
            id = url.Fragment[7..];
        if (id != null)
        {
            if (!Regex.IsMatch(id, @"^[1-9][0-9]*$", RegexOptions.CultureInvariant)) throw new InvalidDataException("Некорректный идентификатор цикла.");
            return "id:" + id;
        }
        var name = NormalizeSeriesText(query["scroll-to"]);
        return name.Length == 0 ? "" : "name:" + name;
    }

    private Uri CanonicalSeriesUrl(Uri url, string selector = null)
    {
        selector ??= SeriesSelector(url);
        var query = new List<string>();
        if (SeriesAuthorPath.Match(url.AbsolutePath).Groups["view"].Value == "novels") query.Add("sort=cycles");
        if (selector.StartsWith("id:", StringComparison.Ordinal)) query.Add("cycle_id=" + selector[3..]);
        else if (selector.StartsWith("name:", StringComparison.Ordinal)) query.Add("scroll-to=" + Uri.EscapeDataString(selector[5..]));
        return new UriBuilder(SystemUrl) { Path = url.AbsolutePath.TrimEnd('/'), Query = string.Join("&", query) }.Uri;
    }

    private static IReadOnlyList<PublicSeriesGroup> SelectSeriesGroups(List<PublicSeriesGroup> groups, string selector)
    {
        if (selector.Length == 0) return groups;
        var selected = groups.Where(group => group.Selector == selector).ToArray();
        if (selected.Length != 1) throw new InvalidDataException("Выбранный цикл не найден на странице автора. Другие циклы не будут подставлены вместо него.");
        return selected;
    }

    private static int ParseSeriesCount(string value)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count > BookSeriesLimits.MaximumBooks)
            throw new InvalidDataException("Число книг в цикле превышает допустимый предел.");
        return count;
    }

    private static decimal? ReadSeriesPosition(string value)
    {
        var match = SeriesPosition.Match(value);
        return match.Success && decimal.TryParse(match.Groups["number"].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var number) ? number : null;
    }

    private static string SeriesText(HtmlNode node) => NormalizeSeriesText(node?.InnerText);
    private static JsonElement SeriesStateObject(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object
            ? value : throw new InvalidDataException("Сайт не вернул данные цикла запрошенной книги.");
    private static string SeriesStateText(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : throw new InvalidDataException("Сайт вернул некорректные данные цикла книги.");
    private static string NormalizeSeriesText(string text) => Regex.Replace(WebUtility.HtmlDecode(text ?? ""), @"\s+", " ").Trim();
    private sealed record PublicSeriesGroup(string Selector, BookSeriesLink Link, int ExpectedCount, List<HtmlNode> Items, string Author);
}
