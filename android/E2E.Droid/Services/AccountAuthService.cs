using Elib2Ebook.ExternalServices.LibSocial;
using Elib2Ebook.ExternalServices.BooksYandex;
using Elib2Ebook.ExternalServices.Boosty;
using Elib2Ebook.ExternalServices.StrokiMts;
using System.Text.Json;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.DomainServices.Misc;
using Elib2Ebook.DomainServices.Http;

namespace E2E.Droid.Services;

public sealed record AccountAuthorizationRequest(string Title, Uri AuthorizationUri, Uri CallbackUri)
{
    public override string ToString() => "AccountAuthorizationRequest { данные входа скрыты }";
}
public interface IAccountAuthorizationBrowser
{
    Task<Uri> AuthorizeAsync(AccountAuthorizationRequest request, CancellationToken ct);
    Task<string> CaptureSessionAsync(BrowserSessionRequest request, CancellationToken ct)
        => throw new NotSupportedException("Захват сеанса в этом браузере не поддерживается.");
}

public enum BrowserSessionSource { LitresSid, YandexCookies, StrokiToken, BoostyAuthCookie, Universal, LibSocialToken }
public sealed record BrowserSessionRequest(string Title, Uri Origin, BrowserSessionSource Source)
{
    public IReadOnlyList<Uri> PageOrigins { get; init; } = [];
    public SiteMirrorRoute Mirror { get; init; }
    public bool Matches(Uri uri) => uri is { IsAbsoluteUri: true, Scheme: "https" }
        && uri.Port == Origin.Port && uri.UserInfo.Length == 0 && (uri.IdnHost == Origin.IdnHost || Source == BrowserSessionSource.Universal
            && CredentialStore.NormalizeHost(uri.AbsoluteUri) == CredentialStore.NormalizeHost(Origin.AbsoluteUri));
}

/// <summary>Сохраняет подтверждённый провайдером вход или ограниченный снимок браузерного сеанса.</summary>
public sealed class AccountAuthService(CredentialStore accounts, IAccountAuthorizationBrowser browser,
    Func<HttpClient> clientFactory = null, LitnetAuthService litnet = null, OwnerDiagnosticsService ownerDiagnostics = null,
    SiteMirrorRegistry mirrors = null)
{
    private int _busy;
    public bool IsBusy => Volatile.Read(ref _busy) != 0;
    public static bool Supports(string host) => HasProfileAdapter(host) || GetSite(host) != null;
    private static bool HasProfileAdapter(string host) => LibSocialOAuth.Supports(host)
        || host is "litnet.com" or "litres.ru" or "books.yandex.ru" or "boosty.to" or "stroki.mts.ru";
    private static SiteEntry GetSite(string host) => SupportedSites.Sites.FirstOrDefault(site => site.Available
        && CredentialStore.NormalizeHost(site.Url) == host);
    public static bool SupportsBrowserMirror(string host) => LibSocialOAuth.Supports(host);
    public SiteMirrorRoute GetBrowserMirror(string host) => SupportsBrowserMirror(host)
        ? (mirrors ?? SiteMirrorRegistry.Shared).Resolve(new Uri("https://" + host)) : null;

    // Идентификатор привязки сохраняется при редактировании. Сверяем также оба адреса и разрешение.
    internal void CheckLoginMirror(string host, SiteMirrorBinding selected)
    {
        if (selected == null) return;
        if (CredentialStore.NormalizeHost(selected.CanonicalOrigin) != host ||
            !(mirrors ?? SiteMirrorRegistry.Shared).Bindings.Contains(selected))
            throw new InvalidOperationException("Настройки зеркала изменились. Выберите его заново.");
        if (!selected.TrustCredentials)
            throw new InvalidOperationException("Включите «Разрешить вход на зеркало» в разделе «Зеркала сайтов».");
    }

    public async Task<SiteAccount> SignInAsync(string host, string name, CancellationToken ct = default, string accountId = null,
        SiteMirrorBinding selectedMirror = null)
    {
        host = CredentialStore.NormalizeHost(host?.Contains("://", StringComparison.Ordinal) == true ? host : "https://" + host);
        CheckLoginMirror(host, selectedMirror);
        if (!Supports(host)) throw new InvalidOperationException("В этой сборке нет загрузчика для выбранного сайта.");
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            throw new InvalidOperationException("Окно входа уже открыто.");
        CancellationTokenSource validationBudget = null;
        var fullTrace = ownerDiagnostics?.Capture;
        fullTrace?.Write("account-start", host);
        async Task<string> OpenBrowserAsync(BrowserSessionRequest request)
        {
            var result = await browser.CaptureSessionAsync(request, ct);
            ct.ThrowIfCancellationRequested();
            CheckLoginMirror(host, selectedMirror);
            fullTrace?.Write("account-capture " + host, result);
            return result;
        }

        try
        {
            var existing = accountId == null ? null : await accounts.GetAccountAsync(host, accountId);
            if (accountId != null && string.IsNullOrEmpty(existing?.Credential.Session?.Subject))
                throw new InvalidOperationException("Не удалось подтвердить владельца прежнего входа. Добавьте новый аккаунт отдельной записью.");
            if (host == "litnet.com")
            {
                // Litnet reader API требует OAuth, а не только cookies страницы. Используем тот же браузер и кнопку подтверждения.
                if (litnet == null) throw new InvalidOperationException("Откройте вход Litnet во вкладке «Сайты».");
                await litnet.SignInAsync(ct);
                return await accounts.GetAccountAsync(host, litnet.SelectedAccountId)
                    ?? throw new InvalidOperationException("Не удалось прочитать сохранённый вход Litnet.");
            }
            if (!HasProfileAdapter(host))
            {
                if (accountId != null)
                    throw new InvalidOperationException("Добавьте браузерный сеанс отдельной записью: сайт не подтвердил владельца прежнего входа.");
                var site = GetSite(host);
                var origin = new UriBuilder(site.Url) { Scheme = "https", Port = -1, Path = "/", Query = "", Fragment = "" }.Uri;
                var loginPath = host switch { "ifreedom.su" => "/auth/", "boovell.ru" => "/login/", _ => null };
                var captured = await OpenBrowserAsync(new($"Вход в {site.Name}",
                    loginPath == null ? origin : new Uri(origin, loginPath), BrowserSessionSource.Universal));
                var snapshot = BrowserSiteSession.FromSiteAuthSession(new(BrowserSiteSession.Kind, captured, host));
                if (loginPath != null)
                {
                    using var sessionClient = CreateValidationClient(fullTrace);
                    validationBudget = StartValidationBudget(sessionClient, ct);
                    snapshot = await WordPressAuthorization.ValidateBrowserSessionAsync(sessionClient, snapshot, origin,
                        loginPath, validationBudget.Token);
                    validationBudget.Token.ThrowIfCancellationRequested();
                    validationBudget.CancelAfter(Timeout.InfiniteTimeSpan);
                }
                // Наличие cookies не доказывает вход в личный аккаунт. Без Subject каждый захват — отдельная запись.
                var sessionName = string.IsNullOrWhiteSpace(name) ? $"Сеанс {(await accounts.GetAccountsAsync(host)).Count + 1}" : name;
                ct.ThrowIfCancellationRequested();
                CheckLoginMirror(host, selectedMirror);
                return await accounts.SaveAccountAsync(host, new(null, null, new(BrowserSiteSession.Kind, snapshot.Serialize())),
                    sessionName)
                    ?? throw new InvalidOperationException("Не удалось сохранить сеанс. Повторите после разблокировки устройства.");
            }
            using var client = CreateValidationClient(fullTrace);
            string token, kind, subject, profileName = null;
            if (LibSocialOAuth.Supports(host))
            {
                // Сайт сам сохраняет контекст OAuth и выполняет возврат. Читаем текущий
                // веб-сеанс только по кнопке пользователя после завершения входа.
                // Выбор зеркала фиксируется до открытия окна; произвольный redirect не расширяет захват.
                // Явный выбор действует только для этого входа и не переключает зеркало скачивания.
                var mirror = selectedMirror == null ? GetBrowserMirror(host)
                    : new SiteMirrorRoute(new Uri(selectedMirror.MirrorOrigin), new Uri(selectedMirror.CanonicalOrigin),
                        new Uri(selectedMirror.MirrorOrigin), selectedMirror.TrustCredentials);
                token = await OpenBrowserAsync(new($"Вход в {host}",
                    LibSocialBrowserSession.StartUri(host, mirror), BrowserSessionSource.LibSocialToken) { Mirror = mirror });
                validationBudget = StartValidationBudget(client, ct);
                subject = await LibSocialOAuth.ValidateProfileAsync(client, host, token, validationBudget.Token);
                kind = "libsocial";
            }
            else
            {
                var yandex = host == "books.yandex.ru";
                var boosty = host == "boosty.to";
                var stroki = host == "stroki.mts.ru";
                var request = new BrowserSessionRequest($"Вход в {host}",
                    new(yandex ? "https://books.yandex.ru/" : boosty ? "https://boosty.to/" : stroki ? "https://stroki.mts.ru/" : "https://www.litres.ru/"),
                    yandex ? BrowserSessionSource.YandexCookies : boosty ? BrowserSessionSource.BoostyAuthCookie : stroki ? BrowserSessionSource.StrokiToken : BrowserSessionSource.LitresSid);
                token = await OpenBrowserAsync(request);
                validationBudget = StartValidationBudget(client, ct);
                if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsControl))
                    throw new InvalidOperationException("Сайт не предоставил сеанс. Войдите в свой аккаунт и повторите попытку.");
                if (yandex)
                {
                    var profile = await BooksYandexSession.ValidateProfileAsync(client, token, validationBudget.Token);
                    profileName = profile.Name;
                    subject = profile.Id;
                    kind = "yandex-cookie";
                }
                else if (boosty)
                {
                    var profile = await BoostySession.ValidateAsync(client, token, validationBudget.Token);
                    profileName = profile.DisplayName;
                    subject = profile.Subject;
                    kind = "boosty-cookie";
                }
                else if (stroki)
                {
                    await StrokiMtsSession.ValidateAsync(client, token, validationBudget.Token);
                    // Стабильный id владельца в публичном контракте профиля не подтверждён.
                    // Каждый новый вход создаёт отдельную запись; прежний аккаунт не подменяется.
                    subject = null;
                    kind = StrokiMtsSession.Kind;
                }
                else
                {
                    var profile = await ValidateLitresAsync(client, token, validationBudget.Token);
                    profileName = profile.Name;
                    subject = profile.Subject;
                    kind = "litres";
                }
            }
            validationBudget.Token.ThrowIfCancellationRequested();
            validationBudget.CancelAfter(Timeout.InfiniteTimeSpan);
            ct.ThrowIfCancellationRequested();
            CheckLoginMirror(host, selectedMirror);
            if (existing != null && (existing.Credential.Session.Kind != kind || existing.Credential.Session.Subject != subject))
                throw new InvalidOperationException("На сайте открыт другой аккаунт. Войдите в прежний или добавьте этот отдельной записью.");
            // Логин и пароль не считываются из страницы. Новый вход не заменяет прежний аккаунт.
            return await accounts.SaveAccountAsync(host, new(null, null, new(kind, token, Subject: subject)),
                string.IsNullOrWhiteSpace(name) ? profileName ?? $"Аккаунт {(await accounts.GetAccountsAsync(host)).Count + 1}" : name,
                accountId)
                ?? throw new InvalidOperationException("Вход подтверждён, но сохранить его не удалось. Повторите после разблокировки устройства.");
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested && validationBudget != null
            && (validationBudget.IsCancellationRequested || error.InnerException is TimeoutException))
        {
            fullTrace?.Write("account-timeout " + host, error.ToString());
            throw new InvalidOperationException("Сайт не ответил вовремя при проверке входа. Проверьте подключение и повторите попытку.");
        }
        catch (OperationCanceledException error) { fullTrace?.Write("account-cancelled " + host, error.ToString()); throw; }
        catch (InvalidOperationException error) { fullTrace?.Write("account-error " + host, error.ToString()); throw; }
        catch (Exception error) when (error is not InvalidOperationException)
        {
            fullTrace?.Write("account-error " + host, error.ToString());
            // Ошибка HTTP/JSON не должна выводить callback, код или ответ сервера.
            throw new InvalidOperationException("Не удалось подтвердить вход на сайте. Проверьте подключение и повторите попытку.");
        }
        finally
        {
            validationBudget?.Dispose();
            try
            {
                fullTrace?.Write("account-end", host);
                // У Litnet есть собственный вход из отдельной панели и собственное автосохранение.
                if (ownerDiagnostics != null && host != "litnet.com")
                    await ownerDiagnostics.AutoSaveAsync(fullTrace, ["Завершена попытка входа на сайт. Подробности — в приватном ZIP."]);
            }
            finally { Interlocked.Exchange(ref _busy, 0); }
        }
    }

    private HttpClient CreateValidationClient(FullDiagnosticTrace fullTrace)
    {
        if (clientFactory != null) return clientFactory();
        HttpMessageHandler handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        if (fullTrace != null) handler = new FullDiagnosticHandler(fullTrace) { InnerHandler = handler };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };
    }

    private static CancellationTokenSource StartValidationBudget(HttpClient client, CancellationToken ct)
    {
        // HttpClient.Timeout при ResponseHeadersRead заканчивается на заголовках.
        // Общий бюджет покрывает также тело и весь обмен OAuth + профиль, но не действия в браузере.
        var limit = TimeSpan.FromSeconds(45);
        if (client.Timeout != Timeout.InfiniteTimeSpan && client.Timeout < limit) limit = client.Timeout;
        var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(limit);
        return budget;
    }

    internal sealed record ValidatedProfile(string Subject, string Name);
    internal static async Task<ValidatedProfile> ValidateLitresAsync(HttpClient client, string sid, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.litres.ru/foundation/api/users/me/detailed");
        request.Headers.Add("Session-Id", sid);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Литрес не подтвердил вход (HTTP {(int)response.StatusCode}). Войдите заново.");
        await response.Content.LoadIntoBufferAsync(1024 * 1024, ct);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = json.RootElement;
        // SID выдаётся и гостю: проверяем id пользователя, а не наличие cookie/карточки книги.
        if (root.ValueKind != JsonValueKind.Object || HasProfileError(root) || !root.TryGetProperty("payload", out var payload)
            || payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("id", out var id)
            || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var number) || number <= 0)
            throw new InvalidOperationException("Литрес не подтвердил вход в личный аккаунт. Завершите вход на сайте.");
        return new(number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            data.TryGetProperty("login", out var login) && login.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(login.GetString()) ? login.GetString() : "Литрес");
    }

    private static bool HasProfileError(JsonElement root)
        => new[] { "error", "errors" }.Any(name => root.TryGetProperty(name, out var error) && error.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => false,
            JsonValueKind.String => !string.IsNullOrEmpty(error.GetString()),
            JsonValueKind.Array => error.GetArrayLength() > 0,
            _ => true
        });
}
