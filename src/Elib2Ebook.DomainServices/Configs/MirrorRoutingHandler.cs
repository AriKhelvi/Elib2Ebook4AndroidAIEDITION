using Microsoft.Extensions.Logging;

namespace Elib2Ebook.DomainServices.Configs;

/// <summary>Меняет только основной origin выбранного сайта; отдельные API и CDN не переадресует.</summary>
public sealed class MirrorRoutingHandler(SiteMirrorRoute route, ILogger logger = null, Action<HttpResponseMessage> onMirrorResponse = null) : DelegatingHandler
{
    private static readonly HashSet<string> AnonymousHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Accept", "Accept-Encoding", "Accept-Language", "User-Agent", "Range", "If-Range", "If-Match",
        "If-None-Match", "If-Modified-Since", "If-Unmodified-Since", "Cache-Control", "Pragma"
    };
    private static readonly HashSet<string> SensitiveQuery = new(StringComparer.OrdinalIgnoreCase)
    { "token", "access_token", "refresh_token", "auth", "authorization", "password", "passwd", "login", "sid", "session", "session_id", "cookie", "api_key" };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var destination = route.Rewrite(request.RequestUri);
        var isMirror = SiteMirrorRoute.SameOrigin(destination, route.MirrorOrigin);
        if (isMirror)
        {
            if (!route.TrustCredentials)
            {
                if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head || request.Content != null || ContainsCredentials(destination))
                    throw new InvalidOperationException("Это зеркало настроено для скачивания без входа. Для отправки данных аккаунта отдельно разрешите вход на этот адрес в настройках зеркала.");
                foreach (var header in request.Headers.Select(x => x.Key).Where(name => !AnonymousHeaders.Contains(name)).ToArray())
                    request.Headers.Remove(header);
            }
            else
            {
                // Host относится к прежнему origin. Cookies из CookieContainer выбирает сам HTTP-транспорт.
                request.Headers.Host = null;
                if (request.Headers.Referrer is { } referer && SiteMirrorRoute.SameOrigin(referer, route.CanonicalOrigin))
                    request.Headers.Referrer = route.Rewrite(referer);
            }
            request.RequestUri = destination;
            logger?.LogDebug("Зеркало: сайт={Site}; адрес={Mirror}; вход={Credentials}", route.CanonicalOrigin.IdnHost,
                route.MirrorOrigin.IdnHost, route.TrustCredentials ? "разрешён пользователем" : "без входа");
        }
        var response = await base.SendAsync(request, token);
        if (isMirror) onMirrorResponse?.Invoke(response);
        return response;
    }

    private static bool ContainsCredentials(Uri uri)
        => uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Any(part => SensitiveQuery.Contains(Uri.UnescapeDataString(part.Split('=', 2)[0])));
}
