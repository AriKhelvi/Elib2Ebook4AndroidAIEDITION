using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.ExternalServices.RanobeOvh.Getters;

/// <summary>InkStory после переезда Manga.ovh: карточка, полное оглавление и страницы текущего веб-ридера.</summary>
public class MangaOvhGetter(BookGetterConfig config) : GetterBase(config)
{
    protected override Uri SystemUrl => new("https://inkstory.net/");
    private string _slug;
    private HtmlDocument _cardDocument;
    private HtmlDocument _tocDocument;

    public override bool IsSameUrl(Uri url) => url is { IsAbsoluteUri: true, IsDefaultPort: true } &&
        string.IsNullOrEmpty(url.UserInfo) && url.Scheme is "https" or "http" &&
        url.IdnHost.ToLowerInvariant() is "inkstory.net" or "www.inkstory.net" or "manga.ovh" or "www.manga.ovh";

    public override async Task<Book> Get(Uri url)
    {
        var match = Regex.Match(url.AbsolutePath, @"^/content/([^/]+)(?:/|$)");
        if (!match.Success) throw new ArgumentException("InkStory: нужна ссылка на книгу из раздела /content/.");
        var slug = match.Groups[1].Value;
        var bookUrl = new Uri(SystemUrl, $"content/{slug}");
        if (_slug != slug)
        {
            _cardDocument = await Config.Client.GetHtmlDocWithTriesAsync(bookUrl);
            _tocDocument = null;
            _slug = slug;
        }
        Config.CancellationToken.ThrowIfCancellationRequested();
        var metadata = Metadata(_cardDocument, bookUrl);
        var names = Authors(metadata).ToArray();
        var book = new Book(bookUrl)
        {
            Title = Text(metadata, "name"), Annotation = Text(metadata, "description"),
            Author = new Author(names.FirstOrDefault() ?? "InkStory"),
            CoAuthors = names.Skip(1).Select(name => new Author(name)).ToArray()
        };
        try
        {
            if (string.IsNullOrWhiteSpace(book.Title)) throw InkStoryData.Invalid("не вернул название книги");
            var cover = Text(metadata, "image");
            if (!string.IsNullOrWhiteSpace(cover)) book.Cover = await SaveImage(ImageAddress(cover));
            if (Config.Options.NoChapters) return book;

            _tocDocument ??= await Config.Client.GetHtmlDocWithTriesAsync(new Uri(bookUrl.AbsoluteUri + "/chapters"));
            var rawBranches = InkStoryData.Array(_tocDocument, "branches");
            if (rawBranches.Any(branch => branch is not JsonObject)) throw InkStoryData.Invalid("вернул повреждённый список веток перевода");
            var branches = rawBranches.OfType<JsonObject>()
                .Where(branch => branch["deleted"]?.GetValue<bool>() != true && Count(branch, "chaptersCount") > 0)
                .OrderByDescending(branch => Count(branch, "chaptersCount")).ThenBy(branch => Text(branch, "id"), StringComparer.Ordinal).ToList();
            if (branches.Count == 0) throw InkStoryData.Invalid("не вернул доступные ветки перевода");
            var selectedBranch = branches[0];
            var branchId = Text(selectedBranch, "id");
            var bookId = Text(selectedBranch, "bookId");
            if (!Guid.TryParse(branchId, out _) || !Guid.TryParse(bookId, out _)) throw InkStoryData.Invalid("вернул неверную ветку перевода");
            var rawToc = InkStoryData.Array(_tocDocument, "chapters");
            if (rawToc.Any(chapter => chapter is not JsonObject)) throw InkStoryData.Invalid("вернул повреждённое оглавление");
            var toc = rawToc.OfType<JsonObject>()
                .Where(chapter => Text(chapter, "branchId") == branchId).ToList();
            if (toc.Count != Count(selectedBranch, "chaptersCount") || toc.Any(chapter =>
                    Text(chapter, "bookId") != bookId || !Guid.TryParse(Text(chapter, "id"), out _) || chapter["number"] == null) ||
                toc.Select(chapter => Text(chapter, "id")).Distinct().Count() != toc.Count)
                throw InkStoryData.Invalid("не вернул полное оглавление выбранной ветки перевода");
            toc = toc.OrderBy(chapter => chapter["volume"]?.GetValue<decimal>() ?? 0)
                .ThenBy(chapter => chapter["number"].GetValue<decimal>()).ToList();
            var selected = SliceToc(toc, Title).ToList();
            if (selected.Count == 0) throw InkStoryData.Invalid("не нашёл глав в выбранном диапазоне");
            Config.Logger.LogInformation("InkStory: выбрана ветка перевода, {Count} глав; для скачивания выбрано {Selected}", toc.Count, selected.Count);
            var chapters = new List<Chapter>();
            book.Chapters = chapters;
            foreach (var entry in selected)
            {
                Config.CancellationToken.ThrowIfCancellationRequested();
                var id = Text(entry, "id");
                var title = Title(entry);
                Config.Logger.LogInformation("Загружаю главу «{Title}»", title);
                var chapterPage = await Config.Client.GetHtmlDocWithTriesAsync(new Uri(bookUrl.AbsoluteUri + "/" + id));
                var chapter = InkStoryData.Chapter(chapterPage, id);
                var imageKey = InkStoryData.String(chapterPage, "decryptionKey");
                if (Text(chapter, "bookId") != bookId || Text(chapter, "branchId") != branchId ||
                    chapter["corrupted"]?.GetValue<bool>() == true || chapter["pages"] is not JsonArray pages || pages.Count == 0)
                    throw InkStoryData.Invalid("не вернул целую главу выбранной ветки перевода");
                var ordered = pages.OfType<JsonObject>().OrderBy(page => Count(page, "index")).ToList();
                if (ordered.Count != pages.Count || ordered.Select(page => Count(page, "index")).Where((index, position) => index != position).Any() ||
                    ordered.Any(page => string.IsNullOrWhiteSpace(Text(page, "image"))))
                    throw InkStoryData.Invalid("вернул неполный или повреждённый список страниц главы");
                var images = new List<TempFile>();
                chapters.Add(new Chapter { Title = title, Images = images });
                foreach (var page in ordered)
                    images.Add(await ReadPageImage(ImageAddress(Text(page, "image")), imageKey));
                chapters[^1].Content = string.Concat(images.Select(image => "<img src=\"" + WebUtility.HtmlEncode(image.FullName) + "\"/>"));
            }
            return book;
        }
        catch { book.Dispose(); throw; }
    }

    protected override HttpRequestMessage GetImageRequestMessage(Uri uri)
    {
        var message = base.GetImageRequestMessage(uri);
        message.Headers.Referrer = SystemUrl;
        return message;
    }

    private async Task<TempFile> ReadPageImage(Uri uri, string publicReaderKey)
    {
        var image = await SaveRequiredImage(uri);
        try
        {
            // Публичный веб-ридер InkStory получает XOR-поток с CDN и раскодирует его
            // service worker'ом, используя ключ из той же доступной страницы главы.
            // Обычные картинки не изменяем; ключ не сохраняем и не выводим в журнал.
            await using var file = new FileStream(image.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 65536, true);
            var header = new byte[16];
            var headerLength = await file.ReadAsync(header, Config.CancellationToken);
            if (IsImage(header.AsSpan(0, headerLength))) return image;
            if (string.IsNullOrEmpty(publicReaderKey) || publicReaderKey.Length > 256)
                throw InkStoryData.Invalid("не вернул данные для чтения страниц этой главы");
            var key = Encoding.UTF8.GetBytes(publicReaderKey);
            for (var i = 0; i < headerLength; i++) header[i] ^= key[i % key.Length];
            if (!IsImage(header.AsSpan(0, headerLength)))
                throw InkStoryData.Invalid("вернул повреждённое изображение страницы");
            file.Position = 0;
            var buffer = new byte[65536];
            var offset = 0;
            int read;
            while ((read = await file.ReadAsync(buffer, Config.CancellationToken)) > 0)
            {
                for (var i = 0; i < read; i++) { buffer[i] ^= key[offset]; offset = (offset + 1) % key.Length; }
                file.Position -= read;
                await file.WriteAsync(buffer.AsMemory(0, read), Config.CancellationToken);
            }
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    private static bool IsImage(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 12 && (
            bytes.StartsWith(new byte[] { 0xff, 0xd8, 0xff }) ||
            bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8) ||
            (bytes.StartsWith("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8)) ||
            (bytes.Slice(4, 4).SequenceEqual("ftyp"u8) && (bytes.Slice(8, 4).SequenceEqual("avif"u8) || bytes.Slice(8, 4).SequenceEqual("avis"u8))) ||
            bytes.StartsWith(new byte[] { 0xff, 0x0a }) || bytes.StartsWith(new byte[] { 0, 0, 0, 12, 0x4a, 0x58, 0x4c, 0x20, 13, 10, 135, 10 }));

    private static JsonObject Metadata(HtmlDocument document, Uri expected)
    {
        foreach (var script in document.DocumentNode.Descendants("script").Where(node => node.GetAttributeValue("type", "") == "application/ld+json"))
        {
            JsonNode data;
            try { data = JsonNode.Parse(script.InnerText); }
            catch (JsonException) { continue; }
            var nodes = data is JsonObject root && root["@graph"] is JsonArray graph ? graph :
                data as JsonArray ?? new JsonArray(data?.DeepClone());
            var book = nodes.OfType<JsonObject>().FirstOrDefault(node => Text(node, "@type") == "ComicSeries" && Text(node, "url")?.TrimEnd('/') == expected.AbsoluteUri);
            if (book != null) return book;
        }
        throw InkStoryData.Invalid("не вернул карточку запрошенной книги; возможно, требуется вход или проверка браузера");
    }

    private static IEnumerable<string> Authors(JsonObject metadata)
        => (metadata["author"] as JsonArray ?? []).OfType<JsonObject>().Select(author => Text(author, "name")).Where(name => !string.IsNullOrWhiteSpace(name)).Distinct();
    private static string Text(JsonObject node, string key) => node[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static int Count(JsonObject node, string key) => node[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number : -1;
    private static string Title(JsonObject chapter) => !string.IsNullOrWhiteSpace(Text(chapter, "title")) ? Text(chapter, "title") :
        "Глава " + chapter["number"].GetValue<decimal>().ToString(CultureInfo.InvariantCulture) +
        (string.IsNullOrWhiteSpace(Text(chapter, "name")) ? "" : ": " + Text(chapter, "name"));
    private static Uri ImageAddress(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" && string.IsNullOrEmpty(uri.UserInfo)
            ? uri : throw InkStoryData.Invalid("вернул неверный адрес изображения");
}
