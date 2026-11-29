using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Elib2Ebook.ExternalServices.StrokiMts;

/// <summary>Токен собственного веб-сеанса Строк, совместимый с API существующего загрузчика.</summary>
public static class StrokiMtsSession
{
    public const string Kind = "stroki-token";
    private static readonly Uri ProfileUri = new("https://stroki.mts.ru/api/clients/profiles");

    public static async Task ValidateAsync(HttpClient client, string token, CancellationToken ct = default)
    {
        ValidateToken(token);
        using var request = CreateApiRequest(ProfileUri, token, "5.53", "5.0");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"Строки не подтвердили вход (HTTP {(int)response.StatusCode}). Войдите на сайте заново.");
        await response.Content.LoadIntoBufferAsync(256 * 1024, ct);
        try
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = json.RootElement;
            // Официальный клиент получает объект data и использует profile.avatar.
            // Карточка книги, пустой JSON и ошибка с HTTP 200 не подтверждают вход.
            if (root.ValueKind != JsonValueKind.Object || HasError(root)
                || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("avatar", out var avatar)
                || avatar.ValueKind is not (JsonValueKind.Null or JsonValueKind.String))
                throw new InvalidOperationException("Строки не вернули подтверждённый профиль. Завершите вход на сайте.");
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Строки вернули неподходящий ответ проверки входа.");
        }
    }

    public static void ValidateToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 16 * 1024 || token.Any(char.IsWhiteSpace) || token.Any(char.IsControl))
            throw new InvalidOperationException("Строки не предоставили пригодный токен входа. Войдите на сайте заново.");
    }

    public static HttpRequestMessage CreateApiRequest(Uri uri, string token, string appVersion, string apiVersion)
    {
        if (uri is not { Scheme: "https", IsDefaultPort: true } || uri.UserInfo.Length != 0
            || uri.IdnHost != "stroki.mts.ru" || !uri.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal))
            throw new InvalidOperationException("Токен Строк нельзя отправлять по этому адресу.");
        if (token != null) ValidateToken(token);
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        // Сервер Строк чувствителен к регистру имён этих заголовков даже в HTTP/1.1.
        request.Headers.Add("install-guid", Guid.NewGuid().ToString());
        request.Headers.Add("app-version", appVersion);
        request.Headers.Add("language", "ru");
        request.Headers.Add("platform", "ios");
        request.Headers.Add("api-version", apiVersion);
        if (token != null) request.Headers.Add("access-token", token);
        var input = "http://stroki.mts.ru" + uri.PathAndQuery + "meg@$h!t";
        request.Headers.Add("signature", Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant());
        return request;
    }

    private static bool HasError(JsonElement root)
        => root.TryGetProperty("error", out var error) && error.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
}
