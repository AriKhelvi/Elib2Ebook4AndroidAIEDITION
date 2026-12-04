using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using HtmlAgilityPack.CssSelectors.NetCore;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.ExternalServices.Topotoon;

/// <summary>Комиксы, доступные для чтения в веб-версии Topotoon. Подписные защищённые выпуски не поддерживаются.</summary>
public sealed class TopotoonGetter(BookGetterConfig config) : GetterBase(config)
{
    protected override Uri SystemUrl => new("https://www.topotoon.ru/");
    private static readonly Uri Api = new("https://backend.topotoon.ru/api/cre8/");
    private JsonElement _card;
    private string _cardId;
    private Uri _bookUrl;

    protected override string GetId(Uri url)
    {
        var match = Regex.Match(url.AbsolutePath, @"^/comics/([^/]+)-([1-9]\d*)(?:/|$)");
        if (!match.Success) throw new ArgumentException("Topotoon: нужна ссылка на комикс из раздела /comics/.");
        return match.Groups[2].Value;
    }

    public override async Task<Book> Get(Uri url)
    {
        var id = GetId(url);
        _bookUrl = new Uri(SystemUrl, "comics/" + url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)[1] + "/");
        Config.CancellationToken.ThrowIfCancellationRequested();
        if (_cardId != id)
        {
            var document = await Config.Client.GetHtmlDocWithTriesAsync(_bookUrl);
            var json = document.QuerySelector("script#__NEXT_DATA__")?.InnerText;
            if (string.IsNullOrWhiteSpace(json)) throw Invalid("не вернул данные карточки комикса");
            try
            {
                using var data = JsonDocument.Parse(json);
                _card = At(data.RootElement, "props", "pageProps", "data", "work", "comic", "data").Clone();
            }
            catch (JsonException) { throw Invalid("вернул повреждённые данные карточки комикса"); }
            _cardId = id;
        }
        var title = Text(_card, "workTitle");
        if (Number(_card, "id")?.ToString(CultureInfo.InvariantCulture) != id || string.IsNullOrWhiteSpace(title))
            throw Invalid("не вернул карточку запрошенного комикса");
        EnsurePublic(_card);
        var authors = At(_card, "contributors");
        var names = authors.ValueKind == JsonValueKind.Array
            ? authors.EnumerateArray().Where(author => Text(author, "role") == "writer")
                .Select(author => Text(author, "name")).Where(name => !string.IsNullOrWhiteSpace(name)).Distinct().ToList()
            : [];
        if (names.Count == 0 && !string.IsNullOrWhiteSpace(Text(At(_card, "author"), "nick")))
            names.Add(Text(At(_card, "author"), "nick"));
        if (names.Count == 0) throw Invalid("не вернул имя автора комикса");
        var book = new Book(_bookUrl)
        {
            Title = title, Author = new Author(names[0]), CoAuthors = names.Skip(1).Select(name => new Author(name)).ToArray(),
            Annotation = Text(_card, "description")
        };
        try
        {
            if (Config.Options.NoChapters) return book;
            // Проверяем полноту оглавления и ограничение выбранного диапазона до запросов страниц.
            var toc = ParseToc(_card);
            var selected = SliceToc(toc, entry => entry.Title).ToList();
            if (selected.Count == 0) throw Invalid("выбранный диапазон не содержит выпусков");
            var chapters = new List<Chapter>();
            foreach (var entry in selected)
            {
                Config.CancellationToken.ThrowIfCancellationRequested();
                Config.Logger.LogInformation("Загружаю выпуск {Title}", entry.Title);
                var address = new Uri(Api, $"public/comic/{id}/episode/{entry.Number.ToString(CultureInfo.InvariantCulture)}/");
                var episode = await GetEpisode(address);
                EnsurePublic(episode);
                if (Number(episode, "id") != entry.Id || Number(episode, "episodeNum") != entry.Number
                    || Number(At(episode, "workInfo"), "id") != Number(_card, "id"))
                    throw Invalid("вернул другой выпуск вместо запрошенного");
                if (Text(episode, "imageStorage") != "list")
                    throw Invalid("использует неподдерживаемый способ хранения страниц этого выпуска");
                var pages = ParsePages(episode);
                var images = new List<TempFile>();
                foreach (var page in pages)
                {
                    Config.CancellationToken.ThrowIfCancellationRequested();
                    // В CBZ изображение — сама страница. NoImage для текстовых иллюстраций здесь неприменим.
                    images.Add(await SaveRequiredImage(page));
                }
                chapters.Add(new Chapter { Title = entry.Title, Images = images,
                    Content = string.Concat(images.Select(image => "<p><img src=\"" + WebUtility.HtmlEncode(image.FullName) + "\"></p>")) });
            }
            book.Chapters = chapters;
            return book;
        }
        catch { book.Dispose(); throw; }
    }

    private async Task<JsonElement> GetEpisode(Uri address)
    {
        using var response = await Config.Client.SendWithTriesAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Referrer = _bookUrl;
            request.Headers.TryAddWithoutValidation("Origin", SystemUrl.GetLeftPart(UriPartial.Authority));
            return request;
        }, cancellationToken: Config.CancellationToken);
        response.EnsureDownloadSuccess();
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(Config.CancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: Config.CancellationToken);
            return document.RootElement.Clone();
        }
        catch (JsonException) { throw Invalid("не вернул список страниц выпуска; возможно, требуется вход или проверка сайта"); }
    }

    private static List<Entry> ParseToc(JsonElement card)
    {
        var raw = At(card, "episodes");
        if (raw.ValueKind != JsonValueKind.Array || Number(card, "episodesCount") != raw.GetArrayLength() || raw.GetArrayLength() == 0)
            throw Invalid("вернул пустое или неполное оглавление");
        var entries = new List<Entry>();
        foreach (var episode in raw.EnumerateArray())
        {
            EnsurePublic(episode);
            var id = Number(episode, "id");
            var number = Number(episode, "episodeNum");
            if (id is null or <= 0 || number is null or < 0 || string.IsNullOrWhiteSpace(Text(episode, "title")))
                throw Invalid("вернул некорректный выпуск в оглавлении");
            if (entries.Any(entry => entry.Id == id || entry.Number == number)) throw Invalid("повторил выпуск в оглавлении");
            entries.Add(new Entry(id.Value, number.Value, Text(episode, "title")));
        }
        return entries.OrderBy(entry => entry.Number).ToList();
    }

    private static List<Uri> ParsePages(JsonElement episode)
    {
        var pages = At(episode, "content", "desktop");
        if (pages.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) pages = At(episode, "content", "mobile");
        if (pages.ValueKind != JsonValueKind.Array || pages.GetArrayLength() == 0)
            throw Invalid("не вернул страницы выпуска; платные или закрытые выпуски нельзя заменить пустым архивом");
        var result = new List<Uri>();
        foreach (var page in pages.EnumerateArray())
        {
            if (!Uri.TryCreate(Text(page, "url"), UriKind.Absolute, out var address) || address.Scheme != "https"
                || !string.IsNullOrEmpty(address.UserInfo) || !address.IsDefaultPort)
                throw Invalid("вернул некорректный адрес страницы комикса");
            if (result.Contains(address)) throw Invalid("повторил страницу комикса");
            result.Add(address);
        }
        return result;
    }

    private static void EnsurePublic(JsonElement value)
    {
        if (!string.IsNullOrWhiteSpace(Text(value, "subscription")) || At(value, "isProtected").ValueKind == JsonValueKind.True)
            throw new NotSupportedException("Этот комикс Topotoon доступен по подписке или защищён. E2E поддерживает выпуски, доступные для чтения в веб-версии. Для этой книги используйте официальное приложение Topotoon.");
    }

    protected override HttpRequestMessage GetImageRequestMessage(Uri uri)
    {
        var request = base.GetImageRequestMessage(uri);
        request.Headers.Referrer = _bookUrl ?? SystemUrl;
        return request;
    }

    private static JsonElement At(JsonElement value, params string[] path)
    {
        foreach (var name in path)
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out value)) return default;
        return value;
    }
    private static string Text(JsonElement value, string name)
        => At(value, name) is { ValueKind: JsonValueKind.String } item ? item.GetString() : null;
    private static decimal? Number(JsonElement value, string name)
        => At(value, name) is { ValueKind: JsonValueKind.Number } item && item.TryGetDecimal(out var number) ? number : null;
    private static InvalidOperationException Invalid(string reason)
        => new($"Topotoon {reason}. Неполный комикс не будет выдан за успешно скачанный.");
    private sealed record Entry(decimal Id, decimal Number, string Title);
}
