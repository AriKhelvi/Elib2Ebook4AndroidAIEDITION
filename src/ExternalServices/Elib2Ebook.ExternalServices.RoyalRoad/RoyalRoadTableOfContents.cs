using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Misc;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;

namespace Elib2Ebook.ExternalServices.RoyalRoad;

internal static class RoyalRoadTableOfContents
{
    private record Entry(long Id, Uri Url, string Title, int? Order);

    public static List<(Uri Url, string Title)> Read(HtmlDocument doc, Uri card)
    {
        var fiction = card.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)[1];
        var expected = ChapterCount(doc);
        var rows = doc.QuerySelectorAll("tr.chapter-row").Select(row =>
        {
            var link = row.QuerySelector("a[href]");
            return Chapter(card, fiction, link?.GetAttributeValue("href", null), link.GetText());
        }).DistinctBy(c => c.Id).ToList();

        // Отрисованная таблица содержит только текущую страницу и учитывает фильтры пользователя.
        var embedded = EmbeddedChapters(doc, card, fiction);
        var chapters = embedded ?? rows;
        if (expected.HasValue && expected != chapters.Count)
            throw new IncompleteBookException($"Royal Road: в оглавлении найдено {chapters.Count} глав из {expected}.");
        if (chapters.Count == 0)
            throw new IncompleteBookException("Royal Road: не удалось прочитать оглавление книги.");

        if (embedded != null)
        {
            var ids = chapters.Select(c => c.Id).ToHashSet();
            if (rows.Any(row => !ids.Contains(row.Id)))
                throw new IncompleteBookException("Royal Road: в данных оглавления пропущены главы из таблицы.");
        }
        if (!expected.HasValue && chapters.Count == rows.Count &&
            doc.QuerySelectorAll(".table-footer .pagination-small li").Count(li => !li.HasClass("nav-arrow")) > 1)
        {
            throw new IncompleteBookException("Royal Road: доступна только одна страница оглавления.");
        }

        return chapters.Select(c => (c.Url, c.Title)).ToList();
    }

    private static int? ChapterCount(HtmlDocument doc)
    {
        foreach (var label in doc.QuerySelectorAll("span.label"))
        {
            var match = Regex.Match(label.GetText(), @"^([0-9]+(?:,[0-9]{3})*)\s+Chapters?$", RegexOptions.IgnoreCase);
            if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.AllowThousands,
                    CultureInfo.InvariantCulture, out var count))
                return count;
        }
        return null;
    }

    private static List<Entry> EmbeddedChapters(HtmlDocument doc, Uri card, string fiction)
    {
        foreach (var script in doc.DocumentNode.Descendants("script"))
        {
            var text = script.InnerHtml;
            var assignment = Regex.Match(text, @"(?m)(?:^|;)[ \t]*window\.chapters\s*=\s*");
            if (!assignment.Success) continue;

            // Читаем ровно одно JSON-значение. В названиях глав встречаются скобки и точки с запятой.
            try
            {
                var bytes = Encoding.UTF8.GetBytes(text[(assignment.Index + assignment.Length)..]);
                var reader = new Utf8JsonReader(bytes);
                using var data = JsonDocument.ParseValue(ref reader);
                var rest = bytes.AsSpan((int)reader.BytesConsumed).TrimStart(" \r\n\t"u8);
                if (!rest.IsEmpty && rest[0] != ';') throw new JsonException();
                var unique = data.RootElement.EnumerateArray()
                    .Select(item => EmbeddedChapter(item, card, fiction))
                    .DistinctBy(c => c.Id).ToList();
                if (!unique.Any(c => c.Order.HasValue)) return unique;
                unique.Sort((a, b) => Nullable.Compare(a.Order, b.Order));
                for (var i = 1; i < unique.Count; i++)
                {
                    if (unique[i].Order == null || unique[i].Order != unique[i - 1].Order + 1)
                        throw new IncompleteBookException("Royal Road: нарушена последовательность глав в оглавлении.");
                }
                return unique;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                throw new IncompleteBookException("Royal Road: не удалось прочитать полные данные оглавления.");
            }
        }
        return null;
    }

    private static Entry EmbeddedChapter(JsonElement item, Uri card, string fiction)
    {
        if ((item.TryGetProperty("isUnlocked", out var unlocked) && unlocked.ValueKind == JsonValueKind.False) ||
            (item.TryGetProperty("hiddenCount", out var hidden) && hidden.ValueKind == JsonValueKind.Number && hidden.GetInt32() > 0))
            throw new IncompleteBookException("Royal Road: часть глав скрыта или недоступна для чтения.");

        var chapter = Chapter(card, fiction,
            item.TryGetProperty("url", out var url) ? url.GetString() : null,
            item.TryGetProperty("title", out var title) ? title.GetString()?.Trim() : null,
            item.TryGetProperty("order", out var order) ? order.GetInt32() : null);
        if (item.TryGetProperty("id", out var id) && id.GetInt64() != chapter.Id)
            throw new IncompleteBookException("Royal Road: ссылка не соответствует номеру главы.");
        return chapter;
    }

    private static Entry Chapter(Uri card, string fiction, string href, string title, int? order = null)
    {
        if (string.IsNullOrWhiteSpace(title) || !Uri.TryCreate(card, href, out var url) ||
            url.Scheme != Uri.UriSchemeHttps || url.IdnHost is not ("royalroad.com" or "www.royalroad.com") ||
            !url.IsDefaultPort || url.UserInfo.Length != 0)
            throw new IncompleteBookException("Royal Road: в оглавлении нет названия или корректной ссылки на главу.");

        var path = Regex.Match(url.AbsolutePath, @"^/fiction/([0-9]+)/(?:[^/]+/)?chapter/([0-9]+)(?:/[^/]+)?/?$");
        if (!path.Success || path.Groups[1].Value != fiction || !long.TryParse(path.Groups[2].Value, out var id) || id <= 0)
            throw new IncompleteBookException("Royal Road: ссылка не ведёт на главу этой книги.");

        return new Entry(id, new Uri(url.GetLeftPart(UriPartial.Path)), title, order);
    }
}
