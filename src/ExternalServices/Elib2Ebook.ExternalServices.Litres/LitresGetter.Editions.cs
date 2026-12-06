using System.Globalization;
using System.Net;
using System.Text.Json;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.DomainServices.Misc;
using Elib2Ebook.ExternalServices.Litres.Types.Response;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.ExternalServices.Litres;

public partial class LitresGetter
{
    /// <summary>Связанные издания сайта, а не проверка покупки или права скачать полную книгу.</summary>
    public async Task<IReadOnlyList<BookEdition>> GetEditionsAsync(Uri url)
    {
        Config.CancellationToken.ThrowIfCancellationRequested();
        if (!long.TryParse(GetBookId(url), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            throw new ArgumentException("Не удалось определить номер книги ЛитРес.", nameof(url));

        var original = await GetEditionMetadataAsync(id, false);
        var editions = new Dictionary<long, LitresEditionMetadata>();
        if (IsSelectableEdition(original)) editions.Add(original.Id, original);
        foreach (var linked in original.LinkedArts ?? [])
            if (IsSelectableEdition(linked) && linked.Id != id)
                editions.TryAdd(linked.Id, linked);

        // У произведения может быть много озвучек и переизданий. Предпочтительную пару
        // сообщает сам сайт; порядок linked_arts не означает выбор конкретного чтеца.
        var preferred = new HashSet<long>();
        var references = (original.AlternativeVersions ?? []).AsEnumerable();
        if (original.AlternativeVersion != null)
            references = references.Append(original.AlternativeVersion);
        foreach (var reference in references.Where(value => value != null && value.Id > 0 && value.Id != id &&
                     (!value.ArtType.HasValue || IsSupportedEditionType(value.ArtType))).DistinctBy(value => value.Id))
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            if (!editions.TryGetValue(reference.Id, out var linked))
            {
                linked = await GetEditionMetadataAsync(reference.Id, true);
                if (!IsSelectableEdition(linked)) continue;
                editions.Add(linked.Id, linked);
            }
            if (!reference.ArtType.HasValue || reference.ArtType == linked.ArtType)
                preferred.Add(linked.Id);
        }

        return editions.Values.Select(art => new BookEdition(EditionUrl(art),
            art.ArtType == LitresArtTypeEnum.Audio ? BookContentKind.Audio : BookContentKind.Text, art.Title.Trim())
        {
            IsOriginal = art.Id == id,
            IsPreferred = preferred.Contains(art.Id),
            Author = string.Join(", ", EditionPersons(art, "author")),
            Narrators = art.ArtType == LitresArtTypeEnum.Audio ? EditionPersons(art, "reader") : [],
            DurationSeconds = art.ArtType == LitresArtTypeEnum.Audio
                ? AudioFiles.ValidDuration(art.AdditionalInfo?.PagesOrSeconds) : null
        }).OrderByDescending(edition => edition.IsOriginal)
          .ThenByDescending(edition => edition.IsPreferred).ToArray();
    }

    private async Task<LitresEditionMetadata> GetEditionMetadataAsync(long id, bool allowNotFound)
    {
        // Один публичный запрос карточки. Ни авторизация, ни /files/grouped, ни Get()
        // здесь не нужны: они могут начать скачивание до выбора пользователем версии.
        var uri = new Uri("https://api.litres.ru/foundation/api/arts/" + id.ToString(CultureInfo.InvariantCulture));
        using var response = await Config.Client.GetAsync(uri, Config.CancellationToken);
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
        {
            Config.Logger.LogWarning("ЛитРес: карточка связанного издания {Id} не найдена (HTTP 404).", id);
            return null;
        }
        response.EnsureDownloadSuccess();
        var body = await response.Content.ReadAsStringAsync(Config.CancellationToken);
        var art = JsonSerializer.Deserialize<LitresStaticResponse<LitresEditionMetadata>>(body)?.Payload?.Data;
        if (art == null || art.Id != id)
            throw new InvalidDataException("ЛитРес вернул некорректную карточку издания.");
        return art;
    }

    private static bool IsSupportedEditionType(LitresArtTypeEnum? type)
        => type is LitresArtTypeEnum.Text or LitresArtTypeEnum.Audio;

    private static bool IsSelectableEdition(LitresEditionMetadata art)
        => art is { Id: > 0 } && IsSupportedEditionType(art.ArtType) && !string.IsNullOrWhiteSpace(art.Title);

    private static string[] EditionPersons(LitresEditionMetadata art, string role)
        => (art.Persons ?? []).Where(person => person?.Role == role && !string.IsNullOrWhiteSpace(person.FullName))
            .Select(person => person.FullName.Trim()).Distinct(StringComparer.Ordinal).ToArray();

    private static Uri EditionUrl(LitresEditionMetadata art)
    {
        var origin = new Uri("https://www.litres.ru/");
        var kind = art.ArtType == LitresArtTypeEnum.Audio ? "audiobook" : "book";
        // API-ссылка остаётся канонической только для того же издания и типа. Чужой
        // домен, query, fragment и некорректный адрес не попадают в последующее скачивание.
        if (!string.IsNullOrWhiteSpace(art.Url) && Uri.TryCreate(origin, art.Url, out var observed) &&
            observed.Scheme == Uri.UriSchemeHttps && observed.IsDefaultPort && string.IsNullOrEmpty(observed.UserInfo) &&
            (observed.Host.Equals("www.litres.ru", StringComparison.OrdinalIgnoreCase) ||
             observed.Host.Equals("litres.ru", StringComparison.OrdinalIgnoreCase)) &&
            observed.AbsolutePath.StartsWith("/" + kind + "/", StringComparison.OrdinalIgnoreCase))
        {
            var last = observed.AbsolutePath.TrimEnd('/').Split('/').Last().Split('-').Last();
            if (long.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out var observedId) && observedId == art.Id)
                return new Uri(origin, observed.AbsolutePath);
        }
        return new Uri(origin, kind + "/" + art.Id.ToString(CultureInfo.InvariantCulture) + "/");
    }
}
