using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Elib2Ebook.DomainServices.Extensions;

namespace Elib2Ebook.ExternalServices.BooksYandex.Getters;

/// <summary>Находит цельный M4A по официальному HLS, не угадывая соседний URL и не обрабатывая DRM.</summary>
internal static class BooksYandexAudioManifest
{
    private const int MaximumBytes = 1024 * 1024;
    internal sealed record AudioSource(Uri Uri, long Bytes);

    public static async Task<AudioSource> ResolveAsync(HttpClient client, Uri uri, CancellationToken ct)
    {
        var text = await ReadAsync(client, uri, ct);
        var lines = Lines(text);
        RejectProtectedManifest(lines);
        if (lines.Any(line => line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)))
        {
            // Варианты текущего сервера отличаются битрейтом. Каждый переход явно указан в manifest.
            var variants = new List<(long Bandwidth, Uri Uri)>();
            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)) continue;
                var attributes = Attributes(lines[i]);
                if (i + 1 >= lines.Length || lines[i + 1].StartsWith('#') ||
                    !attributes.TryGetValue("BANDWIDTH", out var bandwidth) ||
                    !long.TryParse(bandwidth, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value <= 0)
                    throw InvalidManifest();
                variants.Add((value, ResolveUri(uri, lines[++i])));
            }
            if (variants.Count == 0 || variants.Count > 20) throw InvalidManifest();
            uri = variants.OrderByDescending(item => item.Bandwidth).First().Uri;
            lines = Lines(await ReadAsync(client, uri, ct));
        }
        RejectProtectedManifest(lines);
        if (!lines.Contains("#EXT-X-ENDLIST") || lines.Any(line =>
                line.StartsWith("#EXT-X-DISCONTINUITY", StringComparison.Ordinal) ||
                line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)))
            throw InvalidManifest();

        Uri file = null;
        long bytes = 0;
        string range = null;
        var segments = 0;
        try
        {
            foreach (var line in lines)
            {
                ct.ThrowIfCancellationRequested();
                if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
                {
                    if (file != null || segments != 0) throw InvalidManifest();
                    var attributes = Attributes(line);
                    if (!attributes.TryGetValue("URI", out var name) || !attributes.TryGetValue("BYTERANGE", out var mapRange))
                        throw InvalidManifest();
                    file = ResolveUri(uri, name);
                    if (!file.AbsolutePath.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase)) throw InvalidManifest();
                    bytes = AddRange(mapRange, 0);
                }
                else if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
                {
                    if (range != null) throw InvalidManifest();
                    range = line[17..];
                }
                else if (!line.StartsWith('#'))
                {
                    if (file == null || range == null || ResolveUri(uri, line) != file) throw InvalidManifest();
                    bytes = AddRange(range, bytes);
                    range = null;
                    segments++;
                }
            }
        }
        catch (OverflowException) { throw InvalidManifest(); }
        if (file == null || segments == 0 || range != null) throw InvalidManifest();
        return new AudioSource(file, bytes);
    }

    private static long AddRange(string value, long expectedOffset)
    {
        var parts = value.Split('@');
        if (parts.Length > 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count <= 0 ||
            (parts.Length == 2 && (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var offset) || offset != expectedOffset)))
            throw InvalidManifest();
        return checked(expectedOffset + count);
    }

    private static string[] Lines(string text)
    {
        var lines = text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();
        if (lines.Length == 0 || lines[0] != "#EXTM3U") throw InvalidManifest();
        return lines;
    }

    private static void RejectProtectedManifest(IEnumerable<string> lines)
    {
        if (lines.Any(line => line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal) ||
            line.StartsWith("#EXT-X-SESSION-KEY:", StringComparison.Ordinal))) throw InvalidManifest();
    }

    private static Dictionary<string, string> Attributes(string line)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in Regex.Matches(line[(line.IndexOf(':') + 1)..], "(?:^|,)([A-Z0-9-]+)=(?:\"([^\"]*)\"|([^,]*))"))
            if (!result.TryAdd(match.Groups[1].Value, match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value))
                throw InvalidManifest();
        return result;
    }

    private static Uri ResolveUri(Uri origin, string value)
    {
        if (!Uri.TryCreate(origin, value, out var result) || result.Scheme != "https" || result.UserInfo.Length != 0)
            throw InvalidManifest();
        return result;
    }

    private static async Task<string> ReadAsync(HttpClient client, Uri uri, CancellationToken ct)
    {
        ResolveUri(uri, uri.AbsoluteUri);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (client.Timeout != Timeout.InfiniteTimeSpan) budget.CancelAfter(client.Timeout);
        try { return await ReadBodyAsync(client, uri, budget.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new TimeoutException("Яндекс Книги не передали аудиоплейлист за отведённое время.");
        }
    }

    private static async Task<string> ReadBodyAsync(HttpClient client, Uri uri, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureDownloadSuccess();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var bytes = new byte[16384];
        int count;
        while ((count = await stream.ReadAsync(bytes, ct)) != 0)
        {
            if (buffer.Length + count > MaximumBytes) throw InvalidManifest();
            buffer.Write(bytes, 0, count);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }

    private static InvalidOperationException InvalidManifest() =>
        new("Яндекс Книги вернули неподдерживаемый или неполный аудиоплейлист. Полный ZIP не будет сохранён.");
}
