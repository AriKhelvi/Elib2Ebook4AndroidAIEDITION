using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Elib2Ebook.ExternalServices.Boosty;

public sealed record BoostyValidatedSession(string Subject, string DisplayName);

/// <summary>Собственный auth-cookie Boosty; контракт страницы входа и /v1/user/current.</summary>
public static class BoostySession
{
    private static readonly Uri ProfileUri = new("https://api.boosty.to/v1/user/current");

    public static async Task<BoostyValidatedSession> ValidateAsync(HttpClient client, string rawAuthCookie,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var token = ReadAccessToken(rawAuthCookie);
        using var request = new HttpRequestMessage(HttpMethod.Get, ProfileUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.TryAddWithoutValidation("X-App", "web");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException("Boosty не подтвердил сохранённый вход. Войдите в выбранный аккаунт на сайте заново.");
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Boosty не подтвердил вход (HTTP {(int)response.StatusCode}).", null, response.StatusCode);
        await response.Content.LoadIntoBufferAsync(256 * 1024, ct);
        try
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id", out var id))
                throw new InvalidOperationException("Boosty не вернул подтверждённый профиль аккаунта.");
            var subject = id.ValueKind switch
            {
                JsonValueKind.Number when id.TryGetInt64(out var number) && number > 0 => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                JsonValueKind.String => id.GetString(),
                _ => null
            };
            if (string.IsNullOrWhiteSpace(subject) || subject.Length > 128 || subject.Any(char.IsControl) || subject == "0")
                throw new InvalidOperationException("Boosty не вернул идентификатор подтверждённого аккаунта.");
            var name = root.TryGetProperty("name", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            return new(subject, string.IsNullOrWhiteSpace(name) ? "Аккаунт Boosty" : name);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Boosty вернул неподходящий ответ проверки входа.");
        }
    }

    internal static string ReadAccessToken(string rawAuthCookie)
    {
        if (string.IsNullOrWhiteSpace(rawAuthCookie) || rawAuthCookie.Length > 32 * 1024 || rawAuthCookie.Any(char.IsControl))
            throw new InvalidOperationException("Boosty не предоставил пригодный сеанс входа.");
        try
        {
            // CookieManager возвращает percent-encoded значение; декодируем ровно один раз.
            using var json = JsonDocument.Parse(Uri.UnescapeDataString(rawAuthCookie));
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("accessToken", out var access)
                && access.ValueKind == JsonValueKind.String && access.GetString() is { Length: > 0 and < 16384 } token
                && !token.Any(char.IsWhiteSpace) && !token.Any(char.IsControl)) return token;
        }
        catch (Exception error) when (error is JsonException or UriFormatException) { }
        throw new InvalidOperationException("Boosty не предоставил пригодный сеанс входа.");
    }

    internal static string CookieValue(string rawAuthCookie)
    {
        ReadAccessToken(rawAuthCookie);
        return Uri.EscapeDataString(Uri.UnescapeDataString(rawAuthCookie));
    }
}
