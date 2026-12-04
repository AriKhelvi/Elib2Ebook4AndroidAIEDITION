using System.Net;
using Elib2Ebook.DomainServices.Configs;

namespace Elib2Ebook.DomainServices.Http;

/// <summary>Подставляет снимок браузера после выбора конечного origin, отдельно на каждом шаге перенаправления.</summary>
public sealed class BrowserSessionHandler : DelegatingHandler
{
    private static readonly HttpRequestOptionsKey<string> AppliedOrigin = new("Elib2Ebook.BrowserSessionOrigin");
    private readonly BrowserSessionState _state;
    public BrowserSessionHandler(BrowserSiteSession session, CookieContainer loaderCookies = null, bool allowCredentials = true)
        : this(new BrowserSessionState(session, loaderCookies, allowCredentials)) { }
    internal BrowserSessionHandler(BrowserSessionState state) => _state = state;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var origin = _state.Apply(request);
        request.Options.Set(AppliedOrigin, origin);
        var response = await base.SendAsync(request, cancellationToken);
        _state.Update(origin, request.RequestUri, response);
        return response;
    }

    internal static bool WasAppliedTo(HttpRequestMessage request) =>
        request.Options.TryGetValue(AppliedOrigin, out var origin) && origin != null
        && request.RequestUri is { Scheme: "https", IsDefaultPort: true } uri && uri.UserInfo.Length == 0
        && origin == uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
}

// Общая для дополнительных клиентов одного задания, но никогда для разных аккаунтов или заданий.
internal sealed class BrowserSessionState
{
    private readonly BrowserSiteSession _session;
    private readonly CookieContainer _loaderCookies;
    private readonly bool _allowCredentials;
    private readonly object _gate = new();
    private readonly Dictionary<string, Dictionary<string, string>> _headers;
    private readonly Dictionary<string, CookieContainer> _cookies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _browserCookieNames = new(StringComparer.Ordinal);

    internal BrowserSessionState(BrowserSiteSession session, CookieContainer loaderCookies, bool allowCredentials)
    {
        ArgumentNullException.ThrowIfNull(session);
        // Копируем и проверяем: caller не сможет менять словарь токенов уже запущенного задания.
        _session = BrowserSiteSession.Deserialize(session.Serialize());
        _loaderCookies = loaderCookies;
        _allowCredentials = allowCredentials;
        _headers = _session.Scopes.ToDictionary(scope => scope.Origin,
            scope => new Dictionary<string, string>(scope.Headers, StringComparer.OrdinalIgnoreCase), StringComparer.Ordinal);
        foreach (var scope in _session.Scopes)
        {
            var jar = new CookieContainer(128, 128, BrowserSiteSession.MaximumCookieLength);
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in BrowserSiteSession.ParseCookies(scope.Cookie))
            {
                jar.Add(new Uri(scope.Origin), new Cookie(pair.Key, pair.Value, "/") { Secure = true });
                names.Add(pair.Key);
            }
            _cookies.Add(scope.Origin, jar);
            _browserCookieNames.Add(scope.Origin, names);
        }
    }

    internal string Apply(HttpRequestMessage request)
    {
        // HttpClient мог скопировать DefaultRequestHeaders, а redirect — прежние заголовки.
        request.Headers.Remove("Cookie");
        foreach (var name in BrowserSiteSession.AllowedHeaders) request.Headers.Remove(name);
        var uri = request.RequestUri;
        if (!_allowCredentials || uri is not { Scheme: "https", IsDefaultPort: true } || uri.UserInfo.Length != 0)
            return null;
        var origin = uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
        // Чужой Host не должен получить сеанс даже при правильном RequestUri.
        if (request.Headers.Host != null && !request.Headers.Host.Equals(uri.Authority, StringComparison.OrdinalIgnoreCase)) return null;
        lock (_gate)
        {
            if (!_headers.TryGetValue(origin, out var headers)) return null;
            // Браузер может иметь несколько одноимённых cookie с разными Path.
            // CookieContainer отдаёт узкий Path первым — не схлопываем его в root-cookie.
            var pairs = _cookies[origin].GetCookies(uri).Cast<Cookie>().Select(cookie => new KeyValuePair<string, string>(cookie.Name, cookie.Value)).ToList();
            var browserNames = _browserCookieNames[origin];
            // Настройки загрузчика (например mature) допустимы лишь на исходном сайте;
            // они никогда не заменяют одноимённые браузерные cookie.
            if (origin == _session.SiteOrigin && _loaderCookies != null)
                foreach (Cookie cookie in _loaderCookies.GetCookies(uri))
                    if (!browserNames.Contains(cookie.Name)) pairs.Add(new(cookie.Name, cookie.Value));
            if (pairs.Count != 0)
            {
                var header = string.Join("; ", pairs.Select(pair => pair.Key + "=" + pair.Value));
                if (header.Length > BrowserSiteSession.MaximumCookieLength)
                    throw new InvalidOperationException("Сайт вернул слишком большой браузерный сеанс. Откройте сайт и перехватите сеанс заново.");
                request.Headers.TryAddWithoutValidation("Cookie", header);
            }
            foreach (var pair in headers) request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
        }
        if (!string.IsNullOrEmpty(_session.UserAgent))
        {
            request.Headers.Remove("User-Agent");
            request.Headers.TryAddWithoutValidation("User-Agent", _session.UserAgent);
        }
        return origin;
    }

    internal void Update(string origin, Uri requestUri, HttpResponseMessage response)
    {
        if (origin == null || !response.Headers.TryGetValues("Set-Cookie", out var headers)) return;
        lock (_gate)
        {
            foreach (var value in headers.Take(128))
            {
                if (value.Length > BrowserSiteSession.MaximumCookieLength || value.Any(char.IsControl)) continue;
                // CookieContainer учитывает Path/Expires/Max-Age. Отдельная jar запрещает перенос
                // даже Domain=.example на другой origin, включая его поддомены и CDN.
                try
                {
                    _cookies[origin].SetCookies(requestUri, value);
                    // Удалённый/истёкший cookie не разрешает подставить прежний вход из loader jar.
                    // Имена, которыми уже управлял сервер, остаются закреплены за browser jar до конца задания.
                    var names = _browserCookieNames[origin];
                    foreach (Cookie cookie in _cookies[origin].GetAllCookies()) names.Add(cookie.Name);
                    if (names.Sum(name => name.Length) > BrowserSiteSession.MaximumCookieLength)
                        throw new InvalidOperationException("Сайт вернул слишком много параметров сеанса. Откройте сайт и перехватите сеанс заново.");
                }
                catch (CookieException) { /* Некорректный Set-Cookie не выводим в журнал. */ }
            }
        }
    }

    internal string GetCookie(Uri uri, string name)
    {
        if (!_allowCredentials || string.IsNullOrEmpty(name) || uri is not { Scheme: "https", IsDefaultPort: true }
            || uri.UserInfo.Length != 0) return null;
        var origin = uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
        lock (_gate) return _cookies.TryGetValue(origin, out var jar) ? jar.GetCookies(uri)[name]?.Value : null;
    }

    internal IReadOnlyList<Cookie> GetChallengeCookies(Uri originUri)
    {
        var origin = originUri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
        lock (_gate)
        {
            if (!_allowCredentials || origin != _session.SiteOrigin || !_cookies.TryGetValue(origin, out var jar))
                throw new InvalidOperationException("Ручная проверка не может заменить выбранный браузерный вход.");
            var cookies = BrowserChallengeCookies.Snapshot(jar, originUri).ToList();
            if (_loaderCookies != null)
                cookies.AddRange(BrowserChallengeCookies.Snapshot(_loaderCookies, originUri)
                    .Where(cookie => !_browserCookieNames[origin].Contains(cookie.Name)));
            return cookies;
        }
    }

    internal void ApplyChallengeCookies(Uri originUri, IReadOnlyList<Cookie> cookies)
    {
        var origin = originUri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
        var replacement = BrowserChallengeCookies.ValidateAndCopy(originUri, cookies);
        lock (_gate)
        {
            if (!_allowCredentials || origin != _session.SiteOrigin || !_cookies.ContainsKey(origin))
                throw new InvalidOperationException("Ручная проверка не может заменить выбранный браузерный вход.");
            _cookies[origin] = replacement;
            foreach (Cookie cookie in replacement.GetAllCookies()) _browserCookieNames[origin].Add(cookie.Name);
        }
    }

    internal void SetHeader(Uri uri, string name, string value)
    {
        if (!_allowCredentials || uri is not { Scheme: "https", IsDefaultPort: true } || uri.UserInfo.Length != 0
            || !BrowserSiteSession.IsSensitiveHeader(name)
            || value != null && (string.IsNullOrWhiteSpace(value) || value.Length > BrowserSiteSession.MaximumHeaderLength || value.Any(c => c < 0x20 || c > 0x7e)))
            throw new InvalidOperationException("Нельзя обновить заголовок браузерного сеанса для этого адреса.");
        var origin = uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
        lock (_gate)
        {
            if (!_headers.TryGetValue(origin, out var headers))
                throw new InvalidOperationException("Нельзя обновить заголовок браузерного сеанса для этого адреса.");
            if (value == null) headers.Remove(name);
            else headers[name] = value;
        }
    }

    internal void SetApiHeader(Uri siteOrigin, Uri apiOrigin, string name, string value)
    {
        static string HostWithoutWww(Uri uri) => uri.IdnHost.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.IdnHost[4..] : uri.IdnHost;
        if (!_allowCredentials || siteOrigin is not { Scheme: "https", IsDefaultPort: true } || siteOrigin.UserInfo.Length != 0
            || apiOrigin is not { Scheme: "https", IsDefaultPort: true } || apiOrigin.UserInfo.Length != 0
            || apiOrigin.AbsolutePath != "/" || apiOrigin.Query.Length != 0 || apiOrigin.Fragment.Length != 0
            || !HostWithoutWww(siteOrigin).Equals(HostWithoutWww(new Uri(_session.SiteOrigin)), StringComparison.OrdinalIgnoreCase)
            || !(HostWithoutWww(siteOrigin) == "author.today" && apiOrigin.IdnHost == "api.author.today"
                 || HostWithoutWww(siteOrigin) == "bookriver.ru" && apiOrigin.IdnHost == "api.bookriver.ru")
            || !string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(value) || !value.StartsWith("Bearer ", StringComparison.Ordinal) || value.Length <= 7
            || value.Length > BrowserSiteSession.MaximumHeaderLength || value.Any(c => c < 0x20 || c > 0x7e))
            throw new InvalidOperationException("Нельзя подключить API к этому браузерному сеансу.");
        var origin = apiOrigin.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
        lock (_gate)
        {
            if (!_headers.TryGetValue(origin, out var headers))
            {
                if (_headers.Count >= BrowserSiteSession.MaximumScopes)
                    throw new InvalidOperationException("В браузерном сеансе слишком много адресов. Перехватите его заново.");
                _headers[origin] = headers = new(StringComparer.OrdinalIgnoreCase);
                _cookies.Add(origin, new CookieContainer(128, 128, BrowserSiteSession.MaximumCookieLength));
                _browserCookieNames.Add(origin, new(StringComparer.Ordinal));
            }
            headers["Authorization"] = value;
        }
    }
}
