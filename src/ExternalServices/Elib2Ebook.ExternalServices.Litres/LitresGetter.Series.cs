using System.Globalization;
using System.Text.Json;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.ExternalServices.Litres.Types.Response;

namespace Elib2Ebook.ExternalServices.Litres;

public partial class LitresGetter
{
    public bool CanGetSeries(Uri url) => IsSeriesUrl(url) || TrySeriesBookId(url, out _);

    public bool IsSeriesUrl(Uri url) => TrySeriesId(url, out _);

    public async Task<IReadOnlyList<BookSeriesLink>> FindSeriesAsync(Uri bookOrSeriesUrl)
    {
        Config.CancellationToken.ThrowIfCancellationRequested();
        if (TrySeriesId(bookOrSeriesUrl, out var seriesId))
        {
            var details = await ReadSeriesMetadataAsync(seriesId);
            return [ToSeriesLink(details)];
        }
        if (!TrySeriesBookId(bookOrSeriesUrl, out var bookId))
            throw new ArgumentException("Укажите книгу или серию ЛитРес.", nameof(bookOrSeriesUrl));
        var metadata = (await ReadSeriesPayloadAsync<LitresEditionMetadata>($"/arts/{bookId}")).Data;
        if (metadata?.Id != bookId || metadata.Series == null)
            throw new InvalidDataException("ЛитРес не вернул сведения о сериях книги.");
        var result = new Dictionary<long, BookSeriesLink>();
        foreach (var series in metadata.Series)
        {
            if (series is not { Id: > 0 } || string.IsNullOrWhiteSpace(series.Name))
                throw new InvalidDataException("ЛитРес вернул некорректную серию книги.");
            result.TryAdd(series.Id, ToSeriesLink(series));
            if (result.Count > BookSeriesLimits.MaximumSeries)
                throw new InvalidDataException("У книги слишком много серий. Список не будет обрезан.");
        }
        return result.Values.ToArray();
    }

    public async Task<BookSeries> GetSeriesAsync(Uri seriesUrl)
    {
        if (!TrySeriesId(seriesUrl, out var id))
            throw new ArgumentException("Укажите ссылку на серию ЛитРес.", nameof(seriesUrl));
        var series = await ReadSeriesMetadataAsync(id);
        if (series.ArtsCount is > BookSeriesLimits.MaximumBooks)
            throw new InvalidDataException("В серии больше допустимого числа книг. Список не будет обрезан.");
        var path = $"/series/{id}/arts";
        var currentOffset = 0;
        var visitedPages = new HashSet<string>(StringComparer.Ordinal);
        var seenBooks = new HashSet<long>();
        var books = new List<(SeriesBook Book, decimal? Order)>();
        while (path != null)
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            if (visitedPages.Count >= BookSeriesLimits.MaximumPages || !visitedPages.Add(path))
                throw new InvalidDataException("ЛитРес повторил страницу серии или превысил лимит страниц. Список неполный.");
            var payload = await ReadSeriesPayloadAsync<LitresEditionMetadata[]>(path);
            if (payload.Data == null || payload.Pagination == null)
                throw new InvalidDataException("ЛитРес не вернул список книг или данные пагинации серии.");
            if (payload.Data.Length == 0 && !string.IsNullOrWhiteSpace(payload.Pagination.NextPage))
                throw new InvalidDataException("ЛитРес вернул пустую промежуточную страницу серии.");
            foreach (var art in payload.Data)
            {
                if (art is not { Id: > 0 } || string.IsNullOrWhiteSpace(art.Title))
                    throw new InvalidDataException("ЛитРес вернул некорректную книгу в серии.");
                if (!seenBooks.Add(art.Id))
                    throw new InvalidDataException("ЛитРес повторил книгу при чтении страниц серии. Полнота списка не подтверждена.");
                if (books.Count >= BookSeriesLimits.MaximumBooks)
                    throw new InvalidDataException("В серии больше допустимого числа книг. Список не будет обрезан.");
                var memberships = (art.Series ?? []).Where(member => member?.Id == id).ToArray();
                if (memberships.Length != 1)
                    throw new InvalidDataException("ЛитРес вернул книгу без однозначного подтверждения выбранной серии.");
                var (label, order) = ReadSeriesOrder(memberships[0]);
                books.Add((new SeriesBook(EditionUrl(art), art.Title.Trim())
                {
                    Author = string.Join(", ", EditionPersons(art, "author")),
                    NumberLabel = label,
                    UnsupportedReason = art.ArtType switch
                    {
                        LitresArtTypeEnum.Text or LitresArtTypeEnum.Audio => null,
                        LitresArtTypeEnum.Pdf => "Скачивание изданий PDF в этом режиме не поддерживается.",
                        _ => "Скачивание этого формата издания в этом режиме не поддерживается."
                    }
                }, order));
            }
            path = string.IsNullOrWhiteSpace(payload.Pagination.NextPage) ? null : SeriesNextPath(id, payload.Pagination.NextPage);
            if (path != null)
            {
                var nextOffset = int.Parse(path[(path.LastIndexOf('=') + 1)..], CultureInfo.InvariantCulture);
                if (nextOffset <= currentOffset)
                    throw new InvalidDataException("ЛитРес повторил страницу серии. Список неполный.");
                currentOffset = nextOffset;
            }
        }
        if (series.ArtsCount.HasValue && books.Count != series.ArtsCount.Value)
            throw new InvalidDataException($"ЛитРес сообщил {series.ArtsCount.Value} книг, получено {books.Count}. Список серии неполный.");
        var missing = books.Count(book => !book.Order.HasValue);
        var warnings = missing == 0 ? Array.Empty<string>() : missing == books.Count
            ? ["Сайт не указал номера книг; сохранён порядок списка на сайте."]
            : new[] { $"У {missing} книг сайт не указал номер; они показаны в конце." };
        // API по умолчанию сортирует по популярности. art_order задаёт порядок в выбранном цикле.
        var ordered = books.OrderBy(book => !book.Order.HasValue).ThenBy(book => book.Order)
            .Select(book => book.Book).ToArray();
        return new BookSeries(ToSeriesLink(series), ordered, true) { ExpectedCount = series.ArtsCount, Warnings = warnings };
    }

    private async Task<LitresSeriesMetadata> ReadSeriesMetadataAsync(long id)
    {
        var series = (await ReadSeriesPayloadAsync<LitresSeriesMetadata>($"/series/{id}")).Data;
        if (series?.Id != id || string.IsNullOrWhiteSpace(series.Name) || series.ArtsCount is < 0)
            throw new InvalidDataException("ЛитРес вернул некорректные сведения о серии.");
        return series;
    }

    private async Task<LitresSeriesPayload<T>> ReadSeriesPayloadAsync<T>(string path)
    {
        Config.CancellationToken.ThrowIfCancellationRequested();
        // Подтверждённые публичные маршруты /series/{id} и /series/{id}/arts, 06.12.2026.
        using var response = await Config.Client.GetAsync(new Uri("https://api.litres.ru/foundation/api" + path), Config.CancellationToken);
        response.EnsureDownloadSuccess();
        var body = await response.Content.ReadAsStringAsync(Config.CancellationToken);
        return JsonSerializer.Deserialize<LitresSeriesEnvelope<T>>(body)?.Payload
            ?? throw new InvalidDataException("ЛитРес не вернул данные серии.");
    }

    private static (string Label, decimal? Order) ReadSeriesOrder(LitresSeriesMetadata membership)
    {
        var value = membership.ArtOrder.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => membership.SequenceNumber,
            JsonValueKind.String => membership.ArtOrder.GetString(),
            JsonValueKind.Number => membership.ArtOrder.GetRawText(),
            _ => throw new InvalidDataException("ЛитРес вернул некорректный номер книги в серии.")
        };
        if (string.IsNullOrWhiteSpace(value)) return (null, null);
        value = value.Trim();
        if (!decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var number))
            throw new InvalidDataException("ЛитРес вернул некорректный номер книги в серии.");
        return (value, number);
    }

    private static string SeriesNextPath(long id, string nextPage)
    {
        if (!Uri.TryCreate(new Uri("https://api.litres.ru/"), nextPage, out var uri) || uri.Scheme != "https" ||
            uri.IdnHost != "api.litres.ru" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            (uri.AbsolutePath != $"/api/series/{id}/arts" && uri.AbsolutePath != $"/foundation/api/series/{id}/arts"))
            throw new InvalidDataException("ЛитРес вернул пагинацию другого сайта или серии.");
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        if (query.Length != 1 || !query[0].StartsWith("offset=", StringComparison.Ordinal) ||
            !int.TryParse(query[0][7..], NumberStyles.None, CultureInfo.InvariantCulture, out var offset) || offset < 0)
            throw new InvalidDataException("ЛитРес вернул некорректную пагинацию серии.");
        return $"/series/{id}/arts?offset={offset}";
    }

    private BookSeriesLink ToSeriesLink(LitresSeriesMetadata series)
    {
        var url = new Uri(SystemUrl, $"/serii-knig/?id={series.Id.ToString(CultureInfo.InvariantCulture)}");
        if (Uri.TryCreate(SystemUrl, series.Url, out var observed) && TrySeriesId(observed, out var id) && id == series.Id)
            url = observed.AbsolutePath.Trim('/') == "serii-knig" ? url : new Uri(SystemUrl, observed.AbsolutePath);
        return new BookSeriesLink(url, series.Name.Trim());
    }

    private static bool ValidSeriesOrigin(Uri url) => url is { IsAbsoluteUri: true, IsDefaultPort: true } &&
        url.Scheme is "http" or "https" && string.IsNullOrEmpty(url.UserInfo) &&
        (url.IdnHost == "litres.ru" || url.IdnHost == "www.litres.ru");

    private static bool TrySeriesId(Uri url, out long id)
    {
        id = 0;
        if (!ValidSeriesOrigin(url)) return false;
        var parts = url.AbsolutePath.Trim('/').Split('/');
        var raw = parts.Length == 1 && parts[0] == "serii-knig" ? url.GetQueryParameter("id")
            : parts.Length == 2 && parts[0] == "series" ? parts[1].Split('-').Last() : null;
        return long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
    }

    private static bool TrySeriesBookId(Uri url, out long id)
    {
        id = 0;
        if (!ValidSeriesOrigin(url)) return false;
        var parts = url.AbsolutePath.Trim('/').Split('/');
        if (parts.Length != 1 && (parts.Length < 2 || parts[0] is not ("book" or "audiobook"))) return false;
        return long.TryParse(parts.Last().Split('-').Last(), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
    }
}
