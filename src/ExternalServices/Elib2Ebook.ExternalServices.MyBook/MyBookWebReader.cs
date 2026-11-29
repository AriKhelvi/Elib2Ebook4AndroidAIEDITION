using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Extensions;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;

namespace Elib2Ebook.ExternalServices.MyBook;

/// <summary>EPUB из того же prefix/manifest, который использует официальная браузерная читалка MyBook.</summary>
internal static class MyBookWebReader
{
    private const int MaximumManifestItems = 10000;
    private const int MaximumXmlChars = 4 * 1024 * 1024;

    internal sealed record Download(TempFile File, bool IsPreview);

    internal static async Task<Download> DownloadAsync(HttpClient client, Uri readerUri, long bookId,
        string folder, bool includeImages, CancellationToken ct)
    {
        var html = await ReadText(client, readerUri, ct);
        var document = new HtmlDocument();
        document.LoadHtml(html);
        var settings = ReadSettings(document, readerUri, bookId);
        var containerUri = Resolve(settings.Prefix, settings.Prefix, "META-INF/container.xml");
        var containerText = await ReadText(client, containerUri, ct);
        var container = ParseXml(containerText);
        var rootPath = container.Descendants().FirstOrDefault(node => node.Name.LocalName == "rootfile")?.Attribute("full-path")?.Value;
        var opfUri = Resolve(settings.Prefix, settings.Prefix, rootPath);
        var opfText = await ReadText(client, opfUri, ct);
        var opf = ParseXml(opfText);
        var manifest = opf.Descendants().FirstOrDefault(node => node.Name.LocalName == "manifest")?.Elements()
            .Where(node => node.Name.LocalName == "item").ToArray() ?? [];
        var spine = opf.Descendants().FirstOrDefault(node => node.Name.LocalName == "spine")?.Elements()
            .Where(node => node.Name.LocalName == "itemref").ToArray() ?? [];
        if (manifest.Length is 0 or > MaximumManifestItems || spine.Length == 0) throw InvalidReader();
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var resources = new List<(Uri Uri, string Type)>();
        foreach (var item in manifest)
        {
            var id = item.Attribute("id")?.Value;
            var type = item.Attribute("media-type")?.Value ?? "";
            if (string.IsNullOrWhiteSpace(id) || !ids.TryAdd(id, type)) throw InvalidReader();
            resources.Add((Resolve(settings.Prefix, opfUri, item.Attribute("href")?.Value), type));
        }
        // Основной текст нельзя заменять пустым ресурсом: неподдерживаемая версия EPUB
        // должна завершиться понятной ошибкой, а не сохранением пустой книги.
        if (spine.Any(item => !ids.TryGetValue(item.Attribute("idref")?.Value ?? "", out var type)
            || type is not ("application/xhtml+xml" or "text/html"))) throw InvalidReader();

        var file = await TempFile.Create(readerUri, folder, Guid.NewGuid() + ".epub", Array.Empty<byte>());
        try
        {
            await using (var stream = File.Open(file.FilePath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                await AddText(archive, "mimetype", "application/epub+zip", ct);
                await AddText(archive, "META-INF/container.xml", containerText, ct);
                await AddText(archive, EntryName(settings.Prefix, opfUri), opfText, ct);
                var seen = new HashSet<string>(StringComparer.Ordinal) { "mimetype", "META-INF/container.xml", EntryName(settings.Prefix, opfUri) };
                foreach (var resource in resources)
                {
                    ct.ThrowIfCancellationRequested();
                    var name = EntryName(settings.Prefix, resource.Uri);
                    if (!seen.Add(name)) continue;
                    var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
                    // Пустые необязательные ресурсы сохраняют структуру OPF, но не загружают
                    // картинки при отключённой настройке, шрифты, стили и исполняемые scripts.
                    var needed = resource.Type is "application/xhtml+xml" or "text/html" or "application/x-dtbncx+xml"
                        || includeImages && resource.Type.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
                    if (!needed) continue;
                    using var response = await client.GetAsync(resource.Uri, HttpCompletionOption.ResponseHeadersRead, ct);
                    response.EnsureDownloadSuccess();
                    await using var source = await response.Content.ReadAsStreamAsync(ct);
                    await using var target = entry.Open();
                    await source.CopyToAsync(target, ct);
                }
            }
            return new(file, settings.IsPreview);
        }
        catch { file.Dispose(); throw; }
    }

    private static (Uri Prefix, bool IsPreview) ReadSettings(HtmlDocument document, Uri readerUri, long expectedBook)
    {
        const string marker = "window.readerArgs";
        foreach (var script in document.QuerySelectorAll("script"))
        {
            var text = script.InnerText;
            var position = text.IndexOf(marker, StringComparison.Ordinal);
            if (position < 0) continue;
            var remainder = text[(position + marker.Length)..].TrimStart();
            if (!remainder.StartsWith('=')) continue;
            try
            {
                var json = new Utf8JsonReader(Encoding.UTF8.GetBytes(remainder[1..].TrimStart()));
                using var parsed = JsonDocument.ParseValue(ref json);
                var root = parsed.RootElement;
                if (!root.TryGetProperty("id", out var id) || !id.TryGetInt64(out var actual) || actual != expectedBook
                    || !root.TryGetProperty("is_preview", out var preview) || preview.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                    || !root.TryGetProperty("prefix", out var prefix) || prefix.ValueKind != JsonValueKind.String)
                    throw InvalidReader();
                if (!Uri.TryCreate(readerUri, prefix.GetString(), out var origin) || !SameOrigin(readerUri, origin)
                    || origin.Query.Length != 0 || origin.Fragment.Length != 0 || !origin.AbsolutePath.EndsWith('/')
                    || origin.AbsolutePath == "/") throw InvalidReader();
                return (origin, preview.GetBoolean());
            }
            catch (JsonException) { throw InvalidReader(); }
            catch (InvalidOperationException) { throw InvalidReader(); }
        }
        throw InvalidReader();
    }

    private static Uri Resolve(Uri prefix, Uri relativeTo, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl) || path.Contains('\\')
            || !Uri.TryCreate(relativeTo, path, out var uri) || !SameOrigin(prefix, uri)
            || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || !uri.AbsolutePath.StartsWith(prefix.AbsolutePath, StringComparison.Ordinal)) throw InvalidReader();
        _ = EntryName(prefix, uri);
        return uri;
    }

    private static string EntryName(Uri prefix, Uri uri)
    {
        var path = Uri.UnescapeDataString(uri.AbsolutePath[prefix.AbsolutePath.Length..]);
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\\') || path.Contains(':') || path.Any(char.IsControl)
            || path.Split('/').Any(segment => segment is "" or "." or "..")) throw InvalidReader();
        return path;
    }

    private static bool SameOrigin(Uri source, Uri target) => target.Scheme == Uri.UriSchemeHttps && target.UserInfo.Length == 0
        && source.IdnHost == target.IdnHost && source.Port == target.Port;

    private static XDocument ParseXml(string text)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings
            { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = MaximumXmlChars });
            return XDocument.Load(reader);
        }
        catch (XmlException) { throw InvalidReader(); }
    }

    private static async Task<string> ReadText(HttpClient client, Uri uri, CancellationToken ct)
    {
        using var response = await client.GetAsync(uri, ct);
        response.EnsureDownloadSuccess();
        var text = await response.Content.ReadAsStringAsync(ct);
        if (text.Length > MaximumXmlChars) throw InvalidReader();
        return text;
    }

    private static async Task AddText(ZipArchive archive, string name, string text, CancellationToken ct)
    {
        await using var target = archive.CreateEntry(name, CompressionLevel.NoCompression).Open();
        await target.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
    }

    private static InvalidOperationException InvalidReader() => new("MyBook не предоставил корректную книгу браузерной читалке. Проверьте доступ выбранного аккаунта на сайте и повторите вход.");
}
