using Elib2Ebook.DomainServices.Configs;

namespace Elib2Ebook.DomainServices.Http;

/// <summary>Токены API не отправляются на внешние CDN иллюстраций/аудио и пользовательские зеркала.</summary>
public sealed class CredentialHeaderScopeHandler(Options options) : DelegatingHandler
{
    private static readonly HashSet<string> LibSocialHosts = new(StringComparer.OrdinalIgnoreCase)
        { "ranobelib.me", "mangalib.me", "mangalib.org", "hentailib.me", "v2.slashlib.me" };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Снимок браузера уже проверен BrowserSessionHandler по конечному exact-origin.
        // Имена API конкретных legacy-адаптеров здесь не должны обрезать универсальный сеанс.
        if (options.SiteSession?.Kind == BrowserSiteSession.Kind)
        {
            if (!BrowserSessionHandler.WasAppliedTo(request))
            {
                request.Headers.Remove("Cookie");
                foreach (var name in BrowserSiteSession.AllowedHeaders) request.Headers.Remove(name);
            }
            return base.SendAsync(request, cancellationToken);
        }
        bool IsOrigin(string host) => request.RequestUri is { Scheme: "https", IsDefaultPort: true } uri
            && uri.IdnHost.Equals(host, StringComparison.OrdinalIgnoreCase) && uri.UserInfo.Length == 0;
        if (!IsOrigin("api.bookmate.ru")) request.Headers.Remove("auth-token");
        if (!IsOrigin("stroki.mts.ru") || !request.RequestUri.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal))
            request.Headers.Remove("access-token");
        if (!IsOrigin("api.litres.ru")) request.Headers.Remove("Session-Id");
        if (options.SiteSession?.Kind == "yandex-cookie" && (!IsOrigin("books.yandex.ru")
            || !(request.RequestUri.AbsolutePath.StartsWith("/node-api/p/", StringComparison.Ordinal)
                || request.RequestUri.AbsolutePath == "/node-api/bff-graphql-api/")))
            request.Headers.Remove("Cookie");
        var libSocial = options.SiteSession?.Kind == "libsocial" || (options.Url ?? []).Any(value =>
            Uri.TryCreate(value, UriKind.Absolute, out var uri) && LibSocialHosts.Contains(uri.IdnHost));
        if (libSocial && !IsOrigin("api.cdnlibs.org")) request.Headers.Authorization = null;
        if (options.SiteSession?.Kind == "boosty-cookie" && !IsOrigin("api.boosty.to"))
            request.Headers.Authorization = null;
        if (options.LitnetSessionProvider != null && !IsOrigin("superapi.litnet.com"))
            request.Headers.Authorization = null;
        return base.SendAsync(request, cancellationToken);
    }
}
