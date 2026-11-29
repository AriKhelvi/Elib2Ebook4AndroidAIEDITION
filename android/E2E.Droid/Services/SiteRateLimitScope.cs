using System.Net;
using Elib2Ebook.DomainServices.Configs;

namespace E2E.Droid.Services;

/// <summary>После HTTP 429 не начинает новые книги и пробы того же сайта до следующего запуска.</summary>
internal sealed class SiteRateLimitScope
{
    private readonly Dictionary<string, int> _sites = new(StringComparer.OrdinalIgnoreCase);

    internal bool Record(string url, Exception error)
        => IsRateLimited(error) && Record(url, LimitStatus(error));

    internal bool Record(string url, int? status)
    {
        if (status != (int)HttpStatusCode.TooManyRequests &&
            !(status == 418 && Uri.TryCreate(url, UriKind.Absolute, out var uri) && SiteRequestPolicy.Shared.GetMinimumInterval(uri) > TimeSpan.Zero)
            || SiteKey(url) is not { } site) return false;
        lock (_sites) _sites[site] = status.Value;
        return true;
    }

    internal bool TryGetReason(string url, out string reason)
    {
        reason = null;
        if (SiteKey(url) is not { } site) return false;
        int status;
        lock (_sites)
            if (!_sites.TryGetValue(site, out status)) return false;
        reason = $"Пропущено: {site} уже ограничил запросы (HTTP {status}). " +
                 "Оставшиеся книги и проверки этого сайта в текущем запуске пропускаются. Повторите позже.";
        return true;
    }

    internal static bool IsRateLimited(Exception error) => error switch
    {
        SiteRequestLimitException => true,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => true,
        AggregateException aggregate => aggregate.InnerExceptions.Any(IsRateLimited),
        { InnerException: { } nested } => IsRateLimited(nested),
        _ => false
    };

    internal static int LimitStatus(Exception error) => error switch
    {
        SiteRequestLimitException limit => (int)limit.StatusCode.Value,
        AggregateException aggregate => LimitStatus(aggregate.InnerExceptions.First(IsRateLimited)),
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => 429,
        { InnerException: { } nested } => LimitStatus(nested),
        _ => 429
    };

    private static string SiteKey(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? GetterResolver.SiteHost(uri) : null;
}
