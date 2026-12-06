using Elib2Ebook.DomainServices.Configs;

namespace E2E.Droid.Services;

/// <summary>Ограниченный снимок только реально наблюдавшегося сеанса выбранного сайта.</summary>
public sealed class BrowserSessionCapture
{
    private const int MaximumOrigins = BrowserSiteSession.MaximumScopes;
    private const int MaximumHeaderLength = BrowserSiteSession.MaximumHeaderLength;
    private static readonly HashSet<string> HeaderNames = new(BrowserSiteSession.AllowedHeaders, StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();
    private readonly string _siteOrigin;
    private readonly string[] _pageOrigins;
    private readonly Dictionary<string, Dictionary<string, string>> _observed = new(StringComparer.Ordinal);
    private string _pageOrigin;
    private bool _ready, _stopped;
    private int _generation;

    public BrowserSessionCapture(Uri site, IReadOnlyList<Uri> pageOrigins = null)
    {
        _siteOrigin = ExactOrigin(site) ?? throw new ArgumentException("Нужен защищённый адрес сайта.");
        var host = site.IdnHost;
        var counterpart = host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : "www." + host;
        var allowed = new[] { _siteOrigin, "https://" + counterpart };
        _pageOrigins = pageOrigins is { Count: > 0 }
            ? pageOrigins.Select(ExactOrigin).Prepend(_siteOrigin)
                .Where(origin => origin != null && allowed.Contains(origin, StringComparer.Ordinal)).Distinct().ToArray()
            : allowed.Distinct().ToArray();
    }

    public bool MatchesPage(Uri uri)
        => ExactOrigin(uri) is { } origin && _pageOrigins.Contains(origin, StringComparer.Ordinal);

    /// <summary>Новая навигация отбрасывает старые токены, в том числе при смене аккаунта через IdP.</summary>
    public void BeginNavigation(Uri uri)
    {
        lock (_sync)
        {
            _generation++;
            _observed.Clear();
            _ready = false;
            _pageOrigin = !_stopped && MatchesPage(uri) ? ExactOrigin(uri) : null;
        }
    }

    public void CompleteNavigation(Uri uri, bool success)
    {
        lock (_sync)
            _ready = !_stopped && success && _pageOrigin != null && _pageOrigin == ExactOrigin(uri);
    }

    /// <summary>WebView вызывает это в фоновом потоке. Тела запросов, cookies и произвольные заголовки не читаются.</summary>
    public void Observe(Uri uri, IEnumerable<KeyValuePair<string, string>> requestHeaders)
    {
        var origin = ExactOrigin(uri);
        if (origin == null || requestHeaders == null) return;
        // Нельзя хранить все заголовки или URL: там могут быть пароль формы, callback-код и подписанный адрес.
        var auth = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string initiator = null, referer = null;
        foreach (var header in requestHeaders)
        {
            if (header.Key.Equals("Origin", StringComparison.OrdinalIgnoreCase)) initiator = header.Value;
            else if (header.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase)) referer = header.Value;
            else if (HeaderNames.Contains(header.Key) && !string.IsNullOrWhiteSpace(header.Value)
                && header.Value.Length <= MaximumHeaderLength && !header.Value.Any(char.IsControl))
                auth[header.Key] = header.Value;
        }
        if (auth.Count == 0) return;
        lock (_sync)
        {
            if (_stopped || _pageOrigin == null) return;
            // У callback нет frame/initiator API. Для стороннего origin нужен реальный Origin либо Referer сайта.
            // Явный Origin другого сайта важнее Referer: не разрешаем запрос iframe поставщика входа.
            if (!_pageOrigins.Contains(origin, StringComparer.Ordinal)
                && !MatchesInitiator(initiator, referer)) return;
            if (!_observed.TryGetValue(origin, out var headers))
            {
                if (!_pageOrigins.Contains(origin, StringComparer.Ordinal)
                    && _observed.Keys.Count(key => !_pageOrigins.Contains(key, StringComparer.Ordinal)) >= MaximumOrigins - _pageOrigins.Length)
                    return;
                _observed[origin] = headers = new(StringComparer.OrdinalIgnoreCase);
            }
            foreach (var header in auth) headers[header.Key] = header.Value;
        }
    }

    /// <summary>Вызывается только по явной кнопке и на UI-потоке; CookieManager доступен исключительно для выбранных origin.</summary>
    public BrowserSiteSession Capture(Uri currentPage, string userAgent, Func<Uri, string> readCookies)
    {
        ArgumentNullException.ThrowIfNull(readCookies);
        int generation;
        string[] origins;
        Dictionary<string, Dictionary<string, string>> capturedHeaders;
        lock (_sync)
        {
            CheckCurrentPage(currentPage);
            generation = _generation;
            origins = _pageOrigins.Concat(_observed.Keys).Distinct(StringComparer.Ordinal).ToArray();
            capturedHeaders = _observed.ToDictionary(pair => pair.Key,
                pair => new Dictionary<string, string>(pair.Value, StringComparer.OrdinalIgnoreCase), StringComparer.Ordinal);
        }
        // CookieManager может обращаться к потоку WebView. Нельзя удерживать lock, нужный ShouldInterceptRequest.
        var scopes = new List<BrowserSessionScope>();
        foreach (var origin in origins)
        {
            lock (_sync)
            {
                CheckCurrentPage(currentPage);
                if (generation != _generation) throw NavigationChanged();
            }
            // Только корень origin: cookie, видимый на /account, нельзя распространить на весь сайт.
            var cookies = readCookies(new Uri(origin + "/"));
            var headers = capturedHeaders.GetValueOrDefault(origin) ?? new(StringComparer.OrdinalIgnoreCase);
            if (origin != _siteOrigin && string.IsNullOrWhiteSpace(cookies) && headers.Count == 0) continue;
            scopes.Add(new BrowserSessionScope { Origin = origin, Cookie = cookies, Headers = headers });
        }
        if (!scopes.Any(scope => !string.IsNullOrWhiteSpace(scope.Cookie) || scope.Headers.Count != 0))
            throw new InvalidOperationException("Сеанс не найден. Войдите на сайте и повторите захват.");
        var snapshot = new BrowserSiteSession { SiteOrigin = _siteOrigin, UserAgent = userAgent, Scopes = scopes };
        // Общий контракт проверяет объём, формат Cookie и заголовки; исключения не содержат секретов.
        snapshot.Serialize();
        lock (_sync)
        {
            CheckCurrentPage(currentPage);
            if (generation != _generation) throw NavigationChanged();
        }
        return snapshot;
    }

    private void CheckCurrentPage(Uri currentPage)
    {
        if (_stopped || !_ready || !MatchesPage(currentPage) || _pageOrigin != ExactOrigin(currentPage))
            throw NavigationChanged();
    }

    private static InvalidOperationException NavigationChanged()
        => new("Вернитесь на выбранный сайт и дождитесь загрузки страницы.");

    private bool MatchesInitiator(string origin, string referer)
    {
        var source = origin ?? referer;
        return Uri.TryCreate(source, UriKind.Absolute, out var uri) && MatchesPage(uri);
    }

    private static string ExactOrigin(Uri uri) => uri is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true }
        && uri.UserInfo.Length == 0 ? "https://" + uri.IdnHost.ToLowerInvariant() : null;

    public void Stop()
    {
        lock (_sync) { _generation++; _stopped = true; _ready = false; _pageOrigin = null; _observed.Clear(); }
    }

    public override string ToString() => "BrowserSessionCapture { данные входа скрыты }";
}
