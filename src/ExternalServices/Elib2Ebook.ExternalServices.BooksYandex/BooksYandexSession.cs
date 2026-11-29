using System.Net.Http.Json;
using System.Text.Json;
using Elib2Ebook.DomainServices.Extensions;

namespace Elib2Ebook.ExternalServices.BooksYandex;

/// <summary>Официальный веб-сеанс: cookies остаются на books.yandex.ru, API вызывается через его proxy.</summary>
public static class BooksYandexSession
{
    public sealed record SessionProfile(string Id, string Name);
    public const string Kind = "yandex-cookie";
    public const string ProxyBase = "https://books.yandex.ru/node-api/p";
    public const string ProfileEndpoint = "https://books.yandex.ru/node-api/bff-graphql-api/";
    // RootPreload из текущего веб-клиента. Не считаем HTTP 200 или публичную карточку подтверждением входа.
    private const string ProfileQuery = "query RootPreload@bff{userMeta{authenticated}userProfile{id name login}}";

    public static void ValidateCookieHeader(string cookies)
    {
        if (string.IsNullOrWhiteSpace(cookies) || cookies.Length > 32768 || cookies.Any(char.IsControl) ||
            cookies.Split(';').Any(part => string.IsNullOrWhiteSpace(part) || part.IndexOf('=') <= 0))
            throw new InvalidOperationException("Сеанс Яндекс Книг отсутствует или повреждён. Войдите через браузер заново.");
    }

    public static async Task<string> ValidateAsync(HttpClient client, string cookies, CancellationToken ct = default)
        => (await ValidateProfileAsync(client, cookies, ct)).Name;

    public static async Task<SessionProfile> ValidateProfileAsync(HttpClient client, string cookies, CancellationToken ct = default)
    {
        ValidateCookieHeader(cookies);
        using var request = new HttpRequestMessage(HttpMethod.Post, ProfileEndpoint)
        {
            Content = JsonContent.Create(new { query = ProfileQuery })
        };
        request.Headers.Add("Cookie", cookies);
        request.Headers.Add("Apollo-Require-Preflight", "true");
        request.Headers.Referrer = new Uri("https://books.yandex.ru/");
        using var response = await client.SendAsync(request, ct);
        response.EnsureDownloadSuccess();
        try
        {
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("errors", out _) ||
                !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("userMeta", out var meta) || meta.ValueKind != JsonValueKind.Object ||
                !meta.TryGetProperty("authenticated", out var authenticated) || authenticated.ValueKind != JsonValueKind.True ||
                !data.TryGetProperty("userProfile", out var profile) || profile.ValueKind != JsonValueKind.Object ||
                !profile.TryGetProperty("id", out var id) || !HasIdentity(id))
                throw InvalidSession();
            var subject = id.ValueKind == JsonValueKind.String ? id.GetString() : id.GetRawText();
            foreach (var field in new[] { "name", "login" })
                if (profile.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(value.GetString())) return new SessionProfile(subject, value.GetString());
            return new SessionProfile(subject, "Яндекс Книги");
        }
        catch (JsonException) { throw InvalidSession(); }
    }

    private static bool HasIdentity(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => !string.IsNullOrWhiteSpace(value.GetString()),
        JsonValueKind.Number => value.TryGetInt64(out var id) && id > 0,
        _ => false
    };

    private static InvalidOperationException InvalidSession() =>
        new("Яндекс Книги не подтвердили вход. Завершите вход в браузере и повторите проверку.");
}
