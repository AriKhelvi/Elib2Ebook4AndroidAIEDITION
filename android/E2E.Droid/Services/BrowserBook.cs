using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Misc;
using Elib2Ebook.ExternalServices.RoyalRoad;
using Microsoft.Extensions.Logging;

namespace E2E.Droid.Services;

/// <summary>Окно остаётся видимым от открытия оглавления до последней главы. Сеанс не покидает WebView.</summary>
public interface IBookBrowser
{
    Task<IBookWindow> OpenAsync(Uri address, TimeSpan timeout, RequestPacer pacer, CancellationToken ct);
}

public interface IBookWindow : IAsyncDisposable
{
    CancellationToken Closed { get; }
    string Contents { get; }
    Task<string> ReadChapterAsync(Uri address, int number, int total, CancellationToken ct);
}

internal sealed class BrowserBookCancelledException() : OperationCanceledException("Сборка в браузере отменена.");

internal static class BrowserBook
{
    private const int MaxChapters = 2000;
    private const int MaxCharacters = 16_000_000;
    private sealed record Entry(Uri Url, string Title, string Text);

    // Не отправляем браузер по адресам локальных служб и служебным ссылкам из навигации сайта.
    public static bool TryAddress(string value, out Uri address)
    {
        address = null;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096 || value.Any(char.IsControl) || value.Contains('\\') ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || uri.HostNameType != UriHostNameType.Dns || uri.IsLoopback ||
            !uri.IdnHost.Contains('.') || uri.IdnHost.EndsWith('.') ||
            uri.IdnHost.Split('.')[^1] is "local" or "localhost" or "internal" or "lan" or "home" ||
            FormatSupport.IsComic(value) || FormatSupport.IsAudio(value)) return false;

        var path = Uri.UnescapeDataString(uri.AbsolutePath).ToLowerInvariant();
        if (path.Split('/').Any(s => s is "logout" or "log-out" or "signout" or "delete" or "oauth" or "callback" or "unsubscribe" or "purchase")) return false;
        foreach (var field in (uri.Query + "&" + uri.Fragment).Split(['?', '&', '#', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var name = Uri.UnescapeDataString(field.Split('=')[0]).ToLowerInvariant();
            if (name.Contains("token") || name is "password" or "secret" or "session" or "sid" or "key" or "code" or "signature" or "auth" or "action") return false;
        }
        address = uri;
        return true;
    }

    internal static bool SamePage(Uri expected, Uri actual) =>
        expected.IdnHost == actual.IdnHost && expected.PathAndQuery == actual.PathAndQuery && expected.Fragment == actual.Fragment;

    internal static bool CardHost(Uri original, Uri page) => original.IdnHost == page.IdnHost
        || original.IdnHost == "www." + page.IdnHost || page.IdnHost == "www." + original.IdnHost;

    private static string Field(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString()?.Trim() : null;

    private static string Label(string text, string fallback)
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        return string.Concat(text.Take(400).Where(c => !char.IsControl(c))).Trim();
    }

    private static JsonElement Page(string json, Uri expected, bool card, out Uri page)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 3_000_000)
            throw new IncompleteBookException("Браузер не вернул страницу или она слишком велика.");
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!TryAddress(Field(root, "url"), out page) || !(card ? CardHost(expected, page) : SamePage(expected, page)))
            throw new IncompleteBookException("Адрес страницы изменился. Откройте оглавление нужной книги.");
        if (!string.IsNullOrWhiteSpace(Field(root, "error")))
            throw new IncompleteBookException(Label(Field(root, "error"), "Не удалось прочитать страницу."));
        return root.Clone();
    }

    private static List<Entry> Entries(JsonElement data, Uri card, string title)
    {
        var result = new List<Entry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string href, string name, string text)
        {
            if (!TryAddress(href, out var page) || card.IdnHost != page.IdnHost)
                throw new IncompleteBookException("В оглавлении есть ссылка на другой сайт или неподходящий адрес главы.");
            if (page.PathAndQuery == card.PathAndQuery)
            {
                if (string.IsNullOrWhiteSpace(text))
                    throw new IncompleteBookException("Не удалось выделить текст главы на странице оглавления.");
            }
            else
            {
                // Для отдельной страницы не доверяем присланному вместо неё встроенному тексту.
                text = null;
                if (!page.Fragment.StartsWith("#/") && !page.Fragment.StartsWith("#!"))
                    page = new UriBuilder(page) { Fragment = "" }.Uri;
            }
            if (!seen.Add(page.AbsoluteUri)) return;
            if (result.Count == MaxChapters)
                throw new IncompleteBookException($"Слишком большое оглавление. В браузере можно собрать до {MaxChapters} глав.");
            result.Add(new Entry(page, Label(name, $"Глава {result.Count + 1}"), text));
        }

        if (card.IdnHost is "www.royalroad.com" or "royalroad.com")
        {
            var html = Field(data, "royalHtml");
            if (string.IsNullOrWhiteSpace(html))
                throw new IncompleteBookException("Откройте страницу книги Royal Road с полным оглавлением.");
            foreach (var item in RoyalRoadGetter.ParseTableOfContents(html, card))
                Add(item.Url.AbsoluteUri, item.Title, null);
        }
        else if (data.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array)
        {
            foreach (var link in links.EnumerateArray())
                Add(Field(link, "url"), Field(link, "title"), Field(link, "text"));
        }
        if (result.Count == 0 && !string.IsNullOrWhiteSpace(Field(data, "text")))
            Add(card.AbsoluteUri, title, Field(data, "text"));
        if (result.Count == 0)
            throw new IncompleteBookException("Не нашёл оглавление или текст. Откройте страницу со списком глав.");
        return result;
    }

    public static async Task<Book> ReadAsync(IBookBrowser browser, Uri address, Options options, ILogger logger,
        Action<BookPreview> preview, CancellationToken ct)
    {
        if (!TryAddress(address.AbsoluteUri, out _)) throw new InvalidOperationException("Нужна HTTPS-ссылка на текстовую книгу.");
        var pacer = new RequestPacer(options);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(options.Timeout, 5, 3600));
        logger.LogInformation("Открываю книгу во встроенном браузере. Подтвердите оглавление.");
        await using var window = await pacer.SendAsync(() => browser.OpenAsync(address, timeout, pacer, ct), ct, address);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, window.Closed);
        var data = Page(window.Contents, address, true, out var card);
        var title = Label(Field(data, "title"), card.IdnHost);
        var entries = Entries(data, card, title);
        var chapters = new List<Chapter>(entries.Count);
        var book = new Book(new Uri(card.GetLeftPart(UriPartial.Path)))
        {
            Title = title, Author = new Author(Label(Field(data, "author"), card.IdnHost)), Chapters = chapters
        };
        try
        {
            preview?.Invoke(BookPreview.From(book));
            logger.LogInformation("В браузере найдено глав: {Count}", entries.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var length = 0;
            foreach (var entry in entries)
            {
                stop.Token.ThrowIfCancellationRequested();
                int number = chapters.Count + 1;
                logger.LogInformation("Загружаю главу {Number} из {Total} через браузер", number, entries.Count);
                var text = entry.Text;
                if (text == null)
                {
                    try
                    {
                        var json = await pacer.SendAsync(() => window.ReadChapterAsync(entry.Url, number, entries.Count, stop.Token),
                            stop.Token, entry.Url);
                        var page = Page(json, entry.Url, false, out _);
                        text = Field(page, "text");
                    }
                    catch (IncompleteBookException error)
                    {
                        throw new IncompleteBookException($"Глава {number} из {entries.Count}. {error.Message}");
                    }
                    catch (HttpRequestException error) when (error is not SiteRequestLimitException)
                    {
                        throw new HttpRequestException($"Глава {number} из {entries.Count}. {error.Message}", error, error.StatusCode);
                    }
                    catch (TimeoutException error)
                    {
                        throw new TimeoutException($"Глава {number} из {entries.Count}. Браузер не дождался загрузки страницы.", error);
                    }
                }
                if (string.IsNullOrWhiteSpace(text))
                    throw new IncompleteBookException($"В главе {number} из {entries.Count} нет текста.");
                if (!seen.Add(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))))
                    throw new IncompleteBookException($"Глава {number} повторяет уже полученный текст. Проверьте доступ к книге.");
                var content = new StringBuilder();
                foreach (var line in text.AsSpan().EnumerateLines())
                {
                    var paragraph = line.Trim();
                    if (paragraph.IsEmpty) continue;
                    content.Append("<p>").Append(WebUtility.HtmlEncode(paragraph.ToString())).Append("</p>");
                    if (content.Length + length > MaxCharacters)
                        throw new IncompleteBookException("Книга слишком велика для сборки в браузере.");
                }
                length += content.Length;
                chapters.Add(new Chapter { Title = entry.Title, Content = content.ToString() });
            }
            stop.Token.ThrowIfCancellationRequested();
            return book;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && window.Closed.IsCancellationRequested)
        {
            book.Dispose();
            throw new BrowserBookCancelledException();
        }
        catch
        {
            book.Dispose();
            throw;
        }
    }
}
