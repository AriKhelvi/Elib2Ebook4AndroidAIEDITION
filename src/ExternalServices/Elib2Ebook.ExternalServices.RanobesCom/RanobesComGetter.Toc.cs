using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Extensions;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.ExternalServices.RanobesCom;

public partial class RanobesComGetter
{
    private const int MaximumTocPages = 10000;

    private Uri GetTocLink(HtmlDocument doc, Uri bookUrl)
    {
        var link = doc.QuerySelector("div.r-fullstory-btns a[rel='index'], div.r-fullstory-btns a[title~=оглавление]");
        var href = link?.GetAttributeValue("href", "").HtmlDecode();
        if (string.IsNullOrWhiteSpace(href) || !Uri.TryCreate(bookUrl, href, out var target) ||
            !IsTocSiteUrl(target) || !Regex.IsMatch(target.AbsolutePath, @"^/chapters/[^/]+/?$", RegexOptions.CultureInvariant) ||
            target.Query.Length != 0)
            throw new InvalidOperationException("Ranobes не вернул ссылку на оглавление книги. Возможно, сайт изменил страницу или ограничил доступ.");

        var targetId = Regex.Match(target.AbsolutePath, @"^/chapters/(?<id>[1-9][0-9]*)/?$", RegexOptions.CultureInvariant);
        var bookId = Regex.Match(bookUrl.AbsolutePath, @"^/ranobe/(?<id>[1-9][0-9]*)(?:-|\.html)", RegexOptions.CultureInvariant);
        if (targetId.Success && (!bookId.Success || targetId.Groups["id"].Value != bookId.Groups["id"].Value))
            throw new InvalidOperationException("Ranobes вернул оглавление другой книги.");

        // href уже содержит точный маршрут сайта. Нельзя убирать начальный '/':
        // относительно /ranobe/book.html это превращало его в /ranobe/chapters/... (404).
        // Не придумываем оглавление из slug, если сайт не предоставил ссылку.
        return new Uri(SystemUrl, target.AbsolutePath);
    }

    private async Task<IEnumerable<UrlChapter>> GetToc(Uri tocUri)
    {
        var doc = await ReadTocPageAsync(tocUri);
        Config.Logger.LogInformation("Получаю оглавление");
        var current = ReadVueToc(doc, tocUri, 1);
        return current != null ? await GetVueToc(tocUri, current) : await GetLegacyToc(tocUri, doc);
    }

    private async Task<IEnumerable<UrlChapter>> GetVueToc(Uri tocUri, VueTocPage first)
    {
        var result = new List<UrlChapter>();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 1; page <= first.PageCount; page++)
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            var data = page == 1 ? first : ReadVueToc(await ReadTocPageAsync(tocUri.AppendSegment($"page/{page}/")), tocUri, page);
            if (data == null || data.BookId != first.BookId || data.TotalCount != first.TotalCount ||
                data.PageCount != first.PageCount || data.Limit != first.Limit)
                throw new InvalidOperationException("Оглавление Ranobes изменилось между страницами. Неполная книга не будет сохранена; повторите скачивание.");
            foreach (var (id, chapter) in data.Chapters)
            {
                if (!identities.Add(id))
                    throw new InvalidOperationException($"Оглавление Ranobes повторило главу на странице {page}. Неполная книга не будет сохранена.");
                result.Add(chapter);
            }
        }
        if (result.Count != first.TotalCount)
            throw new InvalidOperationException($"Ranobes сообщил {first.TotalCount} глав, получено {result.Count}. Полнота книги не подтверждена.");

        // Публичные страницы оглавления идут от новых глав к старым, включая
        // отдельные части главы. Сохраняем их точный порядок, затем разворачиваем весь список.
        result.Reverse();
        Config.Logger.LogInformation($"Получено {result.Count} глав");
        return SliceToc(result, chapter => chapter.Title);
    }

    private async Task<IEnumerable<UrlChapter>> GetLegacyToc(Uri tocUri, HtmlDocument doc)
    {
        var result = new List<UrlChapter>();
        var urls = new HashSet<Uri>();
        var pages = 1;
        for (var i = 1; i <= pages; i++)
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            if (i > 1) doc = await ReadTocPageAsync(tocUri.AppendSegment($"/page/{i}"));
            foreach (var link in doc.QuerySelectorAll("div.pages a[href]"))
            {
                if (!Uri.TryCreate(tocUri, link.GetAttributeValue("href", string.Empty), out var next) ||
                    next.Scheme != tocUri.Scheme || next.Authority != tocUri.Authority || !IsTocSiteUrl(next))
                    throw new InvalidOperationException("Ranobes вернул некорректную ссылку следующей страницы оглавления.");
                if (next.AbsolutePath.TrimEnd('/') == tocUri.AbsolutePath.TrimEnd('/') && next.Query.Length == 0) continue;
                var match = Regex.Match(next.AbsolutePath,
                    "^" + Regex.Escape(tocUri.AbsolutePath.TrimEnd('/')) + @"/page/(?<page>\d+)/?$");
                if (!match.Success || next.Query.Length != 0 || !int.TryParse(match.Groups["page"].Value, out var page) || page < 1)
                    throw new InvalidOperationException("Ranobes изменил переход между страницами оглавления. Полнота книги не подтверждена.");
                if (page > MaximumTocPages) throw new InvalidOperationException("Слишком много страниц оглавления Ranobes. Загрузка остановлена.");
                pages = Math.Max(pages, page);
            }

            var chapters = doc.QuerySelectorAll("#dle-content > .cat_block.cat_line a[title]")
                .Select(anchor => new UrlChapter(new Uri(tocUri, anchor.Attributes["href"].Value),
                    string.IsNullOrWhiteSpace(anchor.Attributes["title"].Value) ? "Без названия" : anchor.Attributes["title"].Value))
                .ToList();
            if (chapters.Any(chapter => !IsTocSiteUrl(chapter.Url)))
                throw new InvalidOperationException("Ranobes вернул ссылку главы на посторонний сайт.");
            if (chapters.Count == 0 || chapters.Any(chapter => !urls.Add(chapter.Url)))
                throw new InvalidOperationException($"Оглавление Ranobes на странице {i} пусто или повторяется. Неполная книга не будет сохранена.");
            result.AddRange(chapters);
        }

        Config.Logger.LogInformation($"Получено {result.Count} глав");
        result.Reverse();
        return SliceToc(result, chapter => chapter.Title);
    }

    private async Task<HtmlDocument> ReadTocPageAsync(Uri url)
    {
        Config.CancellationToken.ThrowIfCancellationRequested();
        using var response = await Config.Client.SendWithTriesAsync(() => new HttpRequestMessage(HttpMethod.Get, url),
            cancellationToken: Config.CancellationToken);
        response.EnsureDownloadSuccess();
        return (await response.Content.ReadAsStringAsync(Config.CancellationToken)).AsHtmlDoc();
    }

    private VueTocPage ReadVueToc(HtmlDocument doc, Uri tocUri, int requestedPage)
    {
        // Публичный контракт /chapters/161040/, /page/2/, /page/185/ проверен
        // 06.12.2026: window.__DATA__ содержит только метаданные оглавления.
        // Vue navigation строит /chapters/{book_id}/page/{page}/. JS не исполняется.
        var assignment = new Regex(@"^\s*window\.__DATA__\s*=\s*", RegexOptions.CultureInvariant);
        var scripts = doc.QuerySelectorAll("script").Where(node => assignment.IsMatch(node.InnerHtml)).ToArray();
        if (scripts.Length == 0) return null;
        if (scripts.Length != 1) throw InvalidVueToc(requestedPage);
        var script = scripts[0].InnerHtml;
        var json = script[assignment.Match(script).Length..].Trim().TrimEnd(';').TrimEnd();
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var bookId = VuePositiveInt(root, "book_id", requestedPage);
            var pages = VuePositiveInt(root, "pages_count", requestedPage);
            var total = VuePositiveInt(root, "count_all", requestedPage);
            var page = VuePositiveInt(root, "cstart", requestedPage);
            var limit = VuePositiveInt(root, "limit", requestedPage);
            if (pages > MaximumTocPages)
                throw new InvalidOperationException("Слишком много страниц оглавления Ranobes. Загрузка остановлена; список не будет обрезан.");
            var id = bookId.ToString(CultureInfo.InvariantCulture);
            if (tocUri.AbsolutePath.TrimEnd('/') != "/chapters/" + id || page != requestedPage || page > pages ||
                (total + (long)limit - 1) / limit != pages ||
                !root.TryGetProperty("search", out var search) || search.ValueKind != JsonValueKind.String || search.GetString().Length != 0)
                throw InvalidVueToc(requestedPage);
            if (!Uri.TryCreate(tocUri, VueText(root, "book_link", requestedPage), out var bookUrl) || !IsTocSiteUrl(bookUrl) ||
                !Regex.IsMatch(bookUrl.AbsolutePath, @"^/ranobe/" + id + @"(?:-[^/]+)?\.html$", RegexOptions.CultureInvariant))
                throw InvalidVueToc(requestedPage);
            if (!root.TryGetProperty("chapters", out var chapters) || chapters.ValueKind != JsonValueKind.Array ||
                chapters.GetArrayLength() != Math.Min(limit, total - (long)(page - 1) * limit))
                throw InvalidVueToc(requestedPage);

            var result = new List<(string Id, UrlChapter Chapter)>();
            foreach (var item in chapters.EnumerateArray())
            {
                var chapterId = VueText(item, "id", requestedPage);
                var title = VueText(item, "title", requestedPage).HtmlDecode().Trim();
                if (!Regex.IsMatch(chapterId, @"^[1-9][0-9]*$", RegexOptions.CultureInvariant) || title.Length == 0 ||
                    !Uri.TryCreate(tocUri, VueText(item, "link", requestedPage), out var chapterUrl) || !IsTocSiteUrl(chapterUrl) ||
                    !Regex.IsMatch(chapterUrl.AbsolutePath, @"^/[^/]+-" + id + "/" + Regex.Escape(chapterId) + @"\.html$", RegexOptions.CultureInvariant))
                    throw InvalidVueToc(requestedPage);
                result.Add((chapterId, new UrlChapter(new Uri(SystemUrl, chapterUrl.AbsolutePath), title)));
            }
            return new VueTocPage(bookId, pages, total, limit, result);
        }
        catch (JsonException)
        {
            throw InvalidVueToc(requestedPage);
        }
    }

    private bool IsTocSiteUrl(Uri url) => url is { IsAbsoluteUri: true, IsDefaultPort: true } &&
        url.Scheme is "https" or "http" && url.UserInfo.Length == 0 && url.IdnHost == SystemUrl.IdnHost;

    private static int VuePositiveInt(JsonElement root, string name, int page)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
           value.TryGetInt32(out var number) && number > 0 ? number : throw InvalidVueToc(page);

    private static string VueText(JsonElement root, string name, int page)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : throw InvalidVueToc(page);

    private static InvalidOperationException InvalidVueToc(int page)
        => new($"Ranobes вернул неполные или некорректные данные оглавления на странице {page}. Неполная книга не будет сохранена.");

    private sealed record VueTocPage(int BookId, int PageCount, int TotalCount, int Limit, List<(string Id, UrlChapter Chapter)> Chapters);
}
