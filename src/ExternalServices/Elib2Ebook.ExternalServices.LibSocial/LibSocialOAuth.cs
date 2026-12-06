using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elib2Ebook.DomainServices.Configs;

namespace Elib2Ebook.ExternalServices.LibSocial;

public sealed record LibSocialAuthorizationRequest(Uri AuthorizationUri, Uri CallbackUri, string State,
    string CodeVerifier, DateTimeOffset CreatedAtUtc)
{
    public override string ToString() => "LibSocialAuthorizationRequest { данные входа скрыты }";
}

/// <summary>Тот же PKCE-контракт, что у загрузчика; формы и подтверждения пользователь проходит на сайте.</summary>
public static class LibSocialOAuth
{
    private static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase)
        { "ranobelib.me", "mangalib.me", "mangalib.org", "hentailib.me", "v2.slashlib.me" };
    public const string TokenEndpoint = "https://api.cdnlibs.org/api/auth/oauth/token";
    public static bool Supports(string host) => Hosts.Contains(host);

    // SlashLib перешёл на отдельные API и сервер входа. Адреса подтверждены
    // официальным frontend v2.shlib.life 07.12.2026; из ответов/зеркал их не принимаем.
    public static Uri ApiOrigin(string host)
    {
        if (!Supports(host)) throw new ArgumentException("Сайт не поддерживает этот способ входа.");
        return new Uri(host.Equals("v2.slashlib.me", StringComparison.OrdinalIgnoreCase)
            ? "https://hapi.hentaicdn.org/" : "https://api.cdnlibs.org/");
    }

    public static Uri AuthOrigin(string host)
    {
        if (!Supports(host)) throw new ArgumentException("Сайт не поддерживает этот способ входа.");
        return new Uri(host.Equals("v2.slashlib.me", StringComparison.OrdinalIgnoreCase)
            ? "https://auth.hentaicdn.org/" : "https://auth.lib.social/");
    }

    /// <summary>Только API-токен MangaLib общий у .me и .org; правила browser cookies не меняются.</summary>
    public static bool MatchesSession(SiteAuthSession session, Uri site)
    {
        if (session == null || site is not { Scheme: "https", IsDefaultPort: true } || site.UserInfo.Length != 0)
            return false;
        var host = session.Host?.StartsWith("www.", StringComparison.OrdinalIgnoreCase) == true ? session.Host[4..] : session.Host;
        var target = site.IdnHost.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? site.IdnHost[4..] : site.IdnHost;
        if (!Supports(target)) return false;
        if (session.Matches("libsocial", site)) return true;
        return (host?.ToLowerInvariant() is "mangalib.me" or "mangalib.org") && (target is "mangalib.me" or "mangalib.org")
            && session.Matches("libsocial", new Uri("https://" + host));
    }

    public static LibSocialAuthorizationRequest CreateAuthorization(string host)
    {
        if (!Supports(host)) throw new ArgumentException("Сайт не поддерживает этот способ входа.");
        var callback = new Uri($"https://{host}/ru/front/auth/oauth/callback");
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(64));
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var address = new Uri(AuthOrigin(host), "auth/oauth/authorize?scope=&client_id=1&response_type=code&redirect_uri="
            + Uri.EscapeDataString(callback.AbsoluteUri) + "&state=" + state + "&code_challenge=" + challenge
            + "&code_challenge_method=S256&prompt=consent&iframe=false");
        return new(address, callback, state, verifier, DateTimeOffset.UtcNow);
    }

    public static string ValidateCallback(LibSocialAuthorizationRequest request, Uri callback)
    {
        if (callback == null || !callback.IsAbsoluteUri || callback.Scheme != "https" || callback.UserInfo.Length != 0
            || callback.Fragment.Length != 0 || callback.IdnHost != request.CallbackUri.IdnHost
            || callback.Port != request.CallbackUri.Port || callback.AbsolutePath != request.CallbackUri.AbsolutePath
            || DateTimeOffset.UtcNow - request.CreatedAtUtc > TimeSpan.FromMinutes(15))
            throw new InvalidOperationException("Сайт вернул неподходящий адрес завершения входа.");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in callback.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            var key = Uri.UnescapeDataString(pair[0].Replace('+', ' '));
            if (!values.TryAdd(key, pair.Length == 1 ? "" : Uri.UnescapeDataString(pair[1].Replace('+', ' '))))
                throw new InvalidOperationException("Сайт вернул неоднозначный ответ входа.");
        }
        if (!values.TryGetValue("state", out var state) || !CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(request.State)) || values.ContainsKey("error")
            || !values.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code) || code.Any(char.IsControl))
            throw new InvalidOperationException("Сайт не подтвердил текущую попытку входа.");
        return code;
    }

    public static async Task<string> ExchangeAsync(HttpClient client, LibSocialAuthorizationRequest request, Uri callback, CancellationToken ct)
    {
        var code = ValidateCallback(request, callback);
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(ApiOrigin(request.CallbackUri.IdnHost), "api/auth/oauth/token")) { Content = JsonContent.Create(new
        {
            grant_type = "authorization_code", client_id = 1, redirect_uri = request.CallbackUri.AbsoluteUri,
            code_verifier = request.CodeVerifier, code
        }) };
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Сайт не подтвердил вход (HTTP {(int)response.StatusCode}).", null, response.StatusCode);
        await response.Content.LoadIntoBufferAsync(256 * 1024, ct);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (!json.RootElement.TryGetProperty("access_token", out var value) || value.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(value.GetString()) || value.GetString().Any(char.IsControl))
            throw new InvalidOperationException("Сайт не вернул подтверждённый сеанс входа.");
        return value.GetString();
    }

    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Контракт /auth/me подтверждён официальным фронтендом LibSocial: профиль, а не публичная карточка.</summary>
    public static async Task<string> ValidateProfileAsync(HttpClient client, string host, string token, CancellationToken ct)
    {
        if (!Supports(host) || string.IsNullOrWhiteSpace(token) || token.Any(char.IsControl))
            throw new InvalidOperationException("Не найден сеанс LibSocial для этого сайта.");
        var endpoint = new Uri(ApiOrigin(host), "api/auth/me");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("Site-Id", host switch { "ranobelib.me" => "3", "hentailib.me" => "4", "v2.slashlib.me" => "2", _ => "1" });
        // Без Referer защита возвращает 403, а без JSON Accept отказ во входе может перенаправить на публичный каталог.
        request.Headers.Referrer = new Uri($"https://{host}/");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.Forbidden)
            throw new InvalidOperationException("Сайт не разрешил приложению проверить профиль LibSocial (HTTP 403). Вход в браузере при этом может работать. Попробуйте повторить проверку позже.");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"LibSocial не подтвердил профиль (HTTP {(int)response.StatusCode}). Завершите вход на сайте и повторите попытку.");
        if (response.RequestMessage?.RequestUri is not { } finalUri || finalUri != endpoint
            || !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("LibSocial вернул другую страницу вместо личного профиля. Повторите проверку входа позже.");
        await response.Content.LoadIntoBufferAsync(1024 * 1024, ct);
        const string unconfirmedProfile = "LibSocial не подтвердил личный профиль. Войдите на сайте заново.";
        try
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var profile = json.RootElement;
            if (HasProfileError(profile)) throw new InvalidOperationException(unconfirmedProfile);
            if (profile.ValueKind == JsonValueKind.Object && profile.TryGetProperty("data", out var data)) profile = data;
            if (HasProfileError(profile) || profile.ValueKind != JsonValueKind.Object || !profile.TryGetProperty("id", out var id)
                || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var number) || number <= 0)
                throw new InvalidOperationException(unconfirmedProfile);
            return number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(unconfirmedProfile);
        }
    }

    private static bool HasProfileError(JsonElement value) => value.ValueKind == JsonValueKind.Object
        && (HasErrorValue(value, "error") || HasErrorValue(value, "errors")
            || value.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False);

    private static bool HasErrorValue(JsonElement value, string name) => value.TryGetProperty(name, out var error)
        && error.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False => false,
            JsonValueKind.String => !string.IsNullOrEmpty(error.GetString()),
            JsonValueKind.Array => error.GetArrayLength() > 0,
            _ => true
        };
}
