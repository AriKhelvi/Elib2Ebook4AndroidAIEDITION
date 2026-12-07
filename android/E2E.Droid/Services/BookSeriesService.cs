using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.DomainServices.Misc;
using Microsoft.Extensions.Logging;

namespace E2E.Droid.Services;

public sealed record BookSeriesSelection(BookSeriesLink Series, IReadOnlyList<SeriesBook> Books);

/// <summary>Публичные списки серий; вход и доступ к книгам проверяются обычным скачиванием.</summary>
public sealed class BookSeriesService(AppSettings settings, DownloadManager downloads, OwnerDiagnosticsService ownerDiagnostics = null)
{
    public static bool CanLookup(string value)
        => Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var url) && GetterResolver.CanGetSeries(url);

    public static bool IsSeriesUrl(string value)
        => Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var url) && GetterResolver.IsSeriesUrl(url);

    public Task<IReadOnlyList<BookSeriesLink>> FindAsync(string url, CancellationToken token)
        => RunAsync<IReadOnlyList<BookSeriesLink>>(url, token, LookupLinksAsync);

    public Task<BookSeries> GetAsync(string url, CancellationToken token)
        => RunAsync<BookSeries>(url, token, LookupSeriesAsync);

    private async Task<T> RunAsync<T>(string url, CancellationToken token,
        Func<Options, ILogger, CancellationToken, FullDiagnosticTrace, Action<BookGetterConfig>, Task<T>> lookup)
    {
        if (!CanLookup(url)) throw new ArgumentException("Для этой ссылки поиск серий пока не поддерживается.");
        token.ThrowIfCancellationRequested();
        if (!downloads.TryReserveDiagnostics(out var reservation))
            throw new InvalidOperationException("Дождитесь завершения скачивания, диагностики или другого поиска.");
        using (reservation)
        using (var operation = CancellationTokenSource.CreateLinkedTokenSource(token))
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(operation.Token))
        using (downloads.KeepServiceAlive("Ищу книги серии", operation.Cancel))
        {
            var trace = ownerDiagnostics?.Capture;
            var lines = new List<string>();
            var logger = new CallbackLogger(line => { if (lines.Count < 100) lines.Add(line); }, fullTrace: trace);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            var options = new Options
            {
                Url = [url], NoChapters = true, NoImage = true, Additional = false, AllowAudioDownload = false,
                Timeout = Math.Min(settings.Timeout, 60), HeadersTimeoutSeconds = Math.Min(settings.HeadersTimeoutSeconds, 60),
                ReadIdleTimeoutSeconds = Math.Min(settings.ReadIdleTimeoutSeconds, 60),
                Proxy = string.IsNullOrWhiteSpace(settings.Proxy) ? null : settings.Proxy,
                Delay = settings.Delay, DelayMode = settings.DelayMode, CustomDelaySeconds = settings.CustomDelaySeconds,
                TempPath = Path.Combine(FileSystem.CacheDirectory, "series-lookups")
            };
            trace?.Write("series-lookup", "url=" + url);
            try { return await lookup(options, logger, deadline.Token, trace, null); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !operation.IsCancellationRequested)
            {
                throw new TimeoutException("Поиск серии не завершился за три минуты. Неполный список не будет использован.");
            }
            catch (Exception error)
            {
                trace?.Write("series-lookup-error", error.ToString());
                throw;
            }
            finally
            {
                trace?.Write("series-lookup-end", "Поиск серии завершён.");
                if (ownerDiagnostics != null) await ownerDiagnostics.AutoSaveAsync(trace, lines);
            }
        }
    }

    internal static Task<IReadOnlyList<BookSeriesLink>> LookupLinksAsync(Options options, ILogger logger, CancellationToken token,
        FullDiagnosticTrace trace = null, Action<BookGetterConfig> configure = null)
        => LookupAsync(options, logger, token, trace, configure, async (provider, source) =>
        {
            var links = await provider.FindSeriesAsync(source);
            if (links == null || links.Count > BookSeriesLimits.MaximumSeries)
                throw new InvalidOperationException("Сайт вернул некорректный или слишком большой список серий.");
            var result = new List<BookSeriesLink>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var link in links)
            {
                token.ThrowIfCancellationRequested();
                var url = ValidateUrl(link?.Url, source);
                if (!provider.CanGetSeries(url) || !provider.IsSeriesUrl(url))
                    throw new InvalidOperationException("Сайт вернул некорректную ссылку на серию.");
                if (seen.Add(url.AbsoluteUri)) result.Add(link with { Url = url });
            }
            logger.LogInformation("Найдено серий: {Count}", result.Count);
            return (IReadOnlyList<BookSeriesLink>)result;
        });

    internal static Task<BookSeries> LookupSeriesAsync(Options options, ILogger logger, CancellationToken token,
        FullDiagnosticTrace trace = null, Action<BookGetterConfig> configure = null)
        => LookupAsync(options, logger, token, trace, configure, async (provider, source) =>
        {
            if (!provider.IsSeriesUrl(source)) throw new ArgumentException("Сначала выберите серию книги.");
            var series = await provider.GetSeriesAsync(source);
            if (series?.Books == null || !series.IsComplete || series.Books.Count > BookSeriesLimits.MaximumBooks)
                throw new InvalidOperationException("Не получен полный список книг серии. Скачивание по неполному списку не начнётся.");
            var seriesUrl = ValidateUrl(series.Series?.Url, source);
            if (!provider.CanGetSeries(seriesUrl) || !provider.IsSeriesUrl(seriesUrl))
                throw new InvalidOperationException("Сайт вернул другую или некорректную серию.");
            var books = new List<SeriesBook>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var book in series.Books)
            {
                token.ThrowIfCancellationRequested();
                var url = ValidateUrl(book?.Url, source);
                if (provider.IsSeriesUrl(url) ||
                    (string.IsNullOrWhiteSpace(book.UnsupportedReason) &&
                     (!provider.CanGetSeries(url) || !GetterResolver.IsSupported(url))))
                    throw new InvalidOperationException("Сайт вернул некорректную ссылку на книгу серии.");
                if (seen.Add(url.AbsoluteUri)) books.Add(book with { Url = url });
            }
            if (series.ExpectedCount is { } expected && (expected < 0 || expected != books.Count))
                throw new InvalidOperationException("Количество полученных книг не совпадает с размером серии. Неполный список не будет использован.");
            logger.LogInformation("Серия: получено {Count} книг; порядок сайта сохранён. Доступ проверяется при скачивании.", books.Count);
            return series with { Series = series.Series with { Url = seriesUrl }, Books = books };
        });

    private static async Task<T> LookupAsync<T>(Options options, ILogger logger, CancellationToken token,
        FullDiagnosticTrace trace, Action<BookGetterConfig> configure, Func<IBookSeriesProvider, Uri, Task<T>> lookup)
    {
        token.ThrowIfCancellationRequested();
        var supplied = options.Url.Single();
        if (!CanLookup(supplied)) throw new ArgumentException("Неподдерживаемая ссылка для поиска серий.");
        var source = SiteMirrorRegistry.Shared.Canonicalize(new Uri(supplied));
        options.Login = options.Password = null;
        options.SiteSession = null;
        options.LitnetSessionProvider = null;
        options.AuthCachePath = null;
        options.NoChapters = options.NoImage = true;
        options.Additional = options.AllowAudioDownload = false;
        using var config = BookGetterConfig.GetDefault(options, logger, fullTrace: trace);
        config.CancellationToken = token;
        configure?.Invoke(config);
        config.Client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        using var cancellation = token.Register(config.Client.CancelPendingRequests);
        var resolved = GetterResolver.CreateSeriesProvider(config, source);
        using var getter = resolved.Getter;
        // Init загрузчиков может обращаться к API входа (AT) и получать CSRF (Литгород).
        // Публичному каталогу нужны только обычные заголовки, без этих дополнительных запросов.
        config.Client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        config.Client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/json;q=0.9,*/*;q=0.8");
        config.Client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "ru-RU,ru;q=0.9");
        token.ThrowIfCancellationRequested();
        var result = await lookup(resolved.Provider, source);
        token.ThrowIfCancellationRequested();
        return result;
    }

    private static Uri ValidateUrl(Uri value, Uri source)
    {
        if (value is not { IsAbsoluteUri: true, IsDefaultPort: true } || value.UserInfo.Length != 0 ||
            value.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("Сайт вернул небезопасную ссылку в списке серии.");
        var url = SiteMirrorRegistry.Shared.Canonicalize(value);
        static string Host(Uri uri) => uri.IdnHost.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.IdnHost[4..] : uri.IdnHost;
        if (!string.Equals(Host(url), Host(source), StringComparison.OrdinalIgnoreCase) ||
            source.Scheme == "https" && url.Scheme != "https")
            throw new InvalidOperationException("Сайт вернул ссылку серии на другой или незащищённый адрес.");
        return url;
    }
}
