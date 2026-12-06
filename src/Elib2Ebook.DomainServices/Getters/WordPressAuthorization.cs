using System.Net;
using System.Net.Http.Headers;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Http;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.DomainServices.Getters;

/// <summary>Вход через опубликованную форму WordPress; CAPTCHA пользователь проходит в браузере.</summary>
public static class WordPressAuthorization
{
    private const long MaximumPageBytes = 8 * 1024 * 1024;

    public static async Task AuthorizeAsync(BookGetterConfig config, Uri site, string loginPath, string siteName = null)
    {
        siteName ??= site.IdnHost;
        var login = LoginUri(site, loginPath);
        if (config.Options.SiteSession?.Kind == BrowserSiteSession.Kind)
        {
            await ValidateBrowserSessionAsync(config, site, loginPath, siteName);
            return;
        }
        if (!config.HasCredentials) return;
        var doc = await ReadPageAsync(config.Client, login, site, BodyTimeout(config.Client, config.Options.Timeout), config.CancellationToken);
        if (NeedsBrowserChallenge(doc)) throw BrowserRequired(siteName);
        var form = doc.QuerySelector("form#loginform");
        if (form == null || !form.GetAttributeValue("method", "").Equals("post", StringComparison.OrdinalIgnoreCase)
            || form.QuerySelector("input[name='log']") == null || form.QuerySelector("input[name='pwd'][type='password']") == null)
            throw new InvalidOperationException($"{siteName} не вернул ожидаемую форму входа. Войдите через встроенный браузер во вкладке «Сайты».");
        var action = HtmlEntity.DeEntitize(form.GetAttributeValue("action", ""));
        if (string.IsNullOrWhiteSpace(action) || !Uri.TryCreate(login, action, out var target)
            || !SameOrigin(target, site) || target.AbsolutePath != login.AbsolutePath || target.Query.Length != 0 || target.Fragment.Length != 0)
            throw new InvalidOperationException($"{siteName} вернул неподходящий адрес формы входа. Данные входа не отправлены.");

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var input in form.QuerySelectorAll("input[type='hidden'][name]"))
        {
            var name = input.GetAttributeValue("name", "");
            if (name.Length > 128 || fields.Count >= 64 || !fields.TryAdd(name, HtmlEntity.DeEntitize(input.GetAttributeValue("value", ""))))
                throw new InvalidOperationException($"{siteName} вернул неподходящую форму входа. Откройте сайт во встроенном браузере.");
        }
        // iFreedom публикует honeypot как type=text внутри скрытого p; его нельзя заполнять логином.
        if (form.QuerySelector("input[name='aio_special_field']") != null) fields["aio_special_field"] = "";
        // Сохраняем серверные hidden-поля; пароль берём только из выбранного аккаунта.
        fields["log"] = config.Options.Login;
        fields["pwd"] = config.Options.Password;
        fields["redirect_to"] = Root(site).AbsoluteUri;
        fields["rememberme"] = "forever";
        var submit = form.QuerySelector("input[type='submit'][name='wp-submit']");
        if (submit != null) fields["wp-submit"] = HtmlEntity.DeEntitize(submit.GetAttributeValue("value", ""));
        using var request = new HttpRequestMessage(HttpMethod.Post, target) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Referrer = login;
        // Авторизацию не повторяем автоматически. RequestPolicyHandler не переносит тело POST на чужой origin.
        using var response = await config.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, config.CancellationToken);
        var result = await ReadResponseAsync(response, target, site, BodyTimeout(config.Client, config.Options.Timeout), config.CancellationToken);
        // После успешного входа на главной может быть отдельная CAPTCHA комментариев.
        if (!IsAuthenticatedPage(result) && NeedsBrowserChallenge(result)) throw BrowserRequired(siteName);
        if (HasLoginError(result) || result.QuerySelector("form#loginform") != null) throw Unconfirmed(siteName);
        // Отдельный GET проверяет, что сервер действительно узнаёт сохранённый сеанс после POST.
        await ValidateBrowserSessionAsync(config, site, loginPath, siteName);
        config.Logger?.LogInformation("{Site}: вход подтверждён сервером.", siteName);
    }

    public static async Task ValidateBrowserSessionAsync(BookGetterConfig config, Uri site, string loginPath, string siteName = null)
    {
        _ = LoginUri(site, loginPath);
        siteName ??= site.IdnHost;
        var root = Root(site);
        var doc = await ReadPageAsync(config.Client, root, site, BodyTimeout(config.Client, config.Options.Timeout), config.CancellationToken);
        if (!IsAuthenticatedPage(doc) || !HasAuthenticationCookie(config, root)) throw Unconfirmed(siteName);
    }

    /// <summary>Проверка перед сохранением снимка браузера. Переданный клиент должен запрещать автоматические редиректы.</summary>
    public static async Task<BrowserSiteSession> ValidateBrowserSessionAsync(HttpClient client, BrowserSiteSession snapshot, Uri site,
        string loginPath, CancellationToken ct)
    {
        _ = LoginUri(site, loginPath);
        var root = Root(site);
        snapshot = BrowserSiteSession.Deserialize(snapshot.Serialize());
        if (!SameOrigin(new Uri(snapshot.SiteOrigin), root)) throw Unconfirmed(site.IdnHost);
        var state = new BrowserSessionState(snapshot, null, true);
        var names = AuthenticationCookieNames(snapshot, root).ToArray();
        if (!names.Any(name => !string.IsNullOrEmpty(state.GetCookie(root, name)))) throw Unconfirmed(site.IdnHost);
        using var request = PageRequest(root);
        var origin = state.Apply(request);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var doc = await ReadResponseAsync(response, root, site, BodyTimeout(client), ct);
        state.Update(origin, root, response);
        // Сохраняем подтверждённые сервером cookie после ротации, а не прежний снимок браузера.
        using var currentRequest = PageRequest(root);
        state.Apply(currentRequest);
        var currentCookie = currentRequest.Headers.TryGetValues("Cookie", out var cookieValues) ? string.Join("; ", cookieValues) : null;
        if (!IsAuthenticatedPage(doc) || !BrowserSiteSession.ParseCookies(currentCookie)
                .Any(pair => IsAuthenticationCookie(pair.Key) && !string.IsNullOrEmpty(pair.Value)))
            throw Unconfirmed(site.IdnHost);
        var refreshed = snapshot with
        {
            Scopes = snapshot.Scopes.Select(scope => SameOrigin(new Uri(scope.Origin), root) ? scope with { Cookie = currentCookie } : scope).ToArray()
        };
        return BrowserSiteSession.Deserialize(refreshed.Serialize());
    }

    // WordPress формирует этот класс через is_user_logged_in(); Fictioneer использует его в fcn_isLoggedIn.
    public static bool IsAuthenticatedPage(HtmlDocument doc)
        => doc.QuerySelector("body")?.GetAttributeValue("class", "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
            .Contains("logged-in", StringComparer.Ordinal) == true
           && !HasLoginError(doc) && doc.QuerySelector("form#loginform") == null;

    private static bool HasAuthenticationCookie(BookGetterConfig config, Uri site)
    {
        if (config.Options.SiteSession?.Kind == BrowserSiteSession.Kind)
        {
            var snapshot = BrowserSiteSession.FromSiteAuthSession(config.Options.SiteSession);
            return snapshot != null && AuthenticationCookieNames(snapshot, site)
                .Any(name => !string.IsNullOrEmpty(config.GetBrowserCookie(site, name)));
        }
        return config.CookieContainer.GetCookies(site).Cast<Cookie>()
            .Any(cookie => IsAuthenticationCookie(cookie.Name) && !cookie.Expired && !string.IsNullOrEmpty(cookie.Value));
    }

    private static IEnumerable<string> AuthenticationCookieNames(BrowserSiteSession snapshot, Uri site)
        => snapshot.Scopes.Where(scope => SameOrigin(new Uri(scope.Origin), site))
            .SelectMany(scope => BrowserSiteSession.ParseCookies(scope.Cookie))
            .Where(pair => IsAuthenticationCookie(pair.Key) && !string.IsNullOrEmpty(pair.Value)).Select(pair => pair.Key);

    private static bool IsAuthenticationCookie(string name)
        => name.StartsWith("wordpress_logged_in_", StringComparison.Ordinal) && name.Length > "wordpress_logged_in_".Length;

    private static bool HasLoginError(HtmlDocument doc) => doc.QuerySelector("#login_error, .login-error") != null;

    private static bool NeedsBrowserChallenge(HtmlDocument doc)
        => doc.QuerySelector("#attention.capcha, .capcha_image, .g-recaptcha, .h-captcha, input[name='g-recaptcha-response'], textarea[name='g-recaptcha-response'], input[name='h-captcha-response'], iframe[src*='recaptcha'], iframe[src*='hcaptcha']") != null;

    private static async Task<HtmlDocument> ReadPageAsync(HttpClient client, Uri address, Uri site, TimeSpan bodyTimeout, CancellationToken ct)
    {
        using var request = PageRequest(address);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        return await ReadResponseAsync(response, address, site, bodyTimeout, ct);
    }

    private static HttpRequestMessage PageRequest(Uri address)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        request.Headers.Pragma.ParseAdd("no-cache");
        return request;
    }

    private static async Task<HtmlDocument> ReadResponseAsync(HttpResponseMessage response, Uri requested, Uri site, TimeSpan timeout, CancellationToken ct)
    {
        if (!SameOrigin(response.RequestMessage?.RequestUri ?? requested, site))
            throw new InvalidOperationException("Сайт перенаправил проверку входа на другой адрес. Войдите через встроенный браузер.");
        response.EnsureDownloadSuccess();
        if (response.Content == null) throw Unconfirmed(site.IdnHost);
        // ResponseHeadersRead завершает таймер HttpClient на заголовках. Новый таймер начинается
        // только здесь: пользовательская пауза и очередь RequestPolicyHandler не расходуют бюджет тела.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            await response.Content.LoadIntoBufferAsync(MaximumPageBytes, deadline.Token);
            return (await response.Content.ReadAsStringAsync(deadline.Token)).AsHtmlDoc();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new TaskCanceledException("Истекло время чтения ответа сайта при проверке входа.", new TimeoutException(), deadline.Token);
        }
    }

    private static TimeSpan BodyTimeout(HttpClient client, int configuredSeconds = 0)
    {
        var timeout = configuredSeconds > 0 ? TimeSpan.FromSeconds(configuredSeconds) : TimeSpan.FromSeconds(120);
        if (client.Timeout != Timeout.InfiniteTimeSpan && client.Timeout < timeout) timeout = client.Timeout;
        // CancelAfter ограничен UInt32 миллисекундами; даже некорректная внешняя настройка не снимает предел.
        return timeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1) ? TimeSpan.FromMilliseconds(uint.MaxValue - 1) : timeout;
    }

    private static Uri LoginUri(Uri site, string path)
    {
        if (site is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true } || site.UserInfo.Length != 0
            || string.IsNullOrEmpty(path) || !Uri.TryCreate(site, path, out var login) || !SameOrigin(site, login)
            || login.Query.Length != 0 || login.Fragment.Length != 0)
            throw new InvalidOperationException("Неподходящий адрес входа на сайт.");
        return login;
    }

    private static Uri Root(Uri site) => new(site.GetLeftPart(UriPartial.Authority) + "/");
    private static bool SameOrigin(Uri first, Uri second)
        => first is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true } && first.UserInfo.Length == 0
           && second is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true } && second.UserInfo.Length == 0
           && first.IdnHost.Equals(second.IdnHost, StringComparison.OrdinalIgnoreCase) && first.Port == second.Port;
    private static InvalidOperationException BrowserRequired(string site)
        => new($"{site} требует проверку в браузере. Во вкладке «Сайты» откройте сайт, войдите в аккаунт, пройдите проверку и нажмите «Перехватить токен».");
    private static InvalidOperationException Unconfirmed(string site)
        => new($"{site} не подтвердил вход. Проверьте логин и пароль или войдите через встроенный браузер во вкладке «Сайты». Книга не будет сохранена как полная без доступа к выбранным главам.");
}
