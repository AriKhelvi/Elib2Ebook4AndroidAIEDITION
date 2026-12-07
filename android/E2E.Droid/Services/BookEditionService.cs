using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.DomainServices.Misc;
using Microsoft.Extensions.Logging;

namespace E2E.Droid.Services;

/// <summary>Получает публичный список изданий; содержимое и права проверяются только при скачивании.</summary>
public sealed class BookEditionService(AppSettings settings, DownloadManager downloads, OwnerDiagnosticsService ownerDiagnostics = null)
{
    public static bool CanLookup(string value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        uri = SiteMirrorRegistry.Shared.Canonicalize(uri);
        var host = uri.IdnHost.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.IdnHost[4..] : uri.IdnHost;
        var path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (host == "books.yandex.ru")
            return path.Length == 2 && path[0] is "books" or "audiobooks" or "serials";
        return host == "litres.ru" && path.Length > 0 &&
            (path[0] is "book" or "audiobook" || path.Length == 1 && path[0].All(char.IsAsciiDigit));
    }

    public async Task<IReadOnlyList<BookEdition>> FindAsync(string url, CancellationToken token)
    {
        if (!CanLookup(url)) throw new ArgumentException("Укажите ссылку на текстовую книгу или аудиокнигу Яндекс Книг либо ЛитРес.");
        token.ThrowIfCancellationRequested();
        if (!downloads.TryReserveDiagnostics(out var reservation))
            throw new InvalidOperationException("Дождитесь завершения скачивания или диагностики и повторите поиск версий.");
        using (reservation)
        using (var operation = CancellationTokenSource.CreateLinkedTokenSource(token))
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(operation.Token))
        using (downloads.KeepServiceAlive("Ищу текстовую и аудиоверсию", operation.Cancel))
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
                TempPath = Path.Combine(FileSystem.CacheDirectory, "edition-lookups")
            };
            trace?.Write("edition-lookup", "url=" + url);
            try
            {
                var result = await LookupAsync(options, logger, deadline.Token, trace);
                logger.LogInformation("Найдено изданий: {Count}. Доступ к полным файлам проверяется при скачивании.", result.Count);
                return result;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !operation.IsCancellationRequested)
            {
                throw new TimeoutException("Поиск версий не завершился за три минуты. Повторите позже.");
            }
            catch (Exception error)
            {
                trace?.Write("edition-lookup-error", error.ToString());
                throw;
            }
            finally
            {
                trace?.Write("edition-lookup-end", "Поиск версий завершён.");
                if (ownerDiagnostics != null) await ownerDiagnostics.AutoSaveAsync(trace, lines);
            }
        }
    }

    internal static async Task<IReadOnlyList<BookEdition>> LookupAsync(Options options, ILogger logger, CancellationToken token,
        FullDiagnosticTrace trace = null, Action<BookGetterConfig> configure = null)
    {
        token.ThrowIfCancellationRequested();
        var supplied = options.Url.Single();
        if (!CanLookup(supplied)) throw new ArgumentException("Неподдерживаемая ссылка для поиска версий.");
        var url = SiteMirrorRegistry.Shared.Canonicalize(new Uri(supplied));
        // Поиск публичный: не передаём ни сохранённый вход, ни cookies из других операций.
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
        using var getter = GetterResolver.Create(config, url);
        if (getter is not IBookEditionProvider provider)
            throw new InvalidOperationException("Этот сайт пока не предоставляет выбор текстовой и аудиоверсии.");
        await getter.Init();
        token.ThrowIfCancellationRequested();
        var editions = await provider.GetEditionsAsync(url);
        token.ThrowIfCancellationRequested();
        var canonicalHost = url.IdnHost.Replace("www.", "", StringComparison.OrdinalIgnoreCase);
        if (editions.Count == 0) throw new InvalidOperationException("Сайт не вернул текстовых или аудиоизданий для этой ссылки.");
        foreach (var edition in editions)
        {
            if (edition.Url == null || !CanLookup(edition.Url.AbsoluteUri) || edition.Url.Scheme != "https" ||
                edition.Url.IdnHost.Replace("www.", "", StringComparison.OrdinalIgnoreCase) != canonicalHost ||
                edition.Kind is not (BookContentKind.Text or BookContentKind.Audio) ||
                FormatSupport.IsAudio(edition.Url.AbsoluteUri) != (edition.Kind == BookContentKind.Audio))
                throw new InvalidOperationException("Сайт вернул некорректную ссылку на связанную версию.");
        }
        return editions.DistinctBy(edition => edition.Url.AbsoluteUri).ToArray();
    }
}
