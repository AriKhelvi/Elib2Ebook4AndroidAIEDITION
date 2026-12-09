using System.Globalization;
using System.Text;
using System.Text.Json;
using Elib2Ebook.ExternalServices.LibSocial;
using Elib2Ebook.DomainServices.Configs;

namespace E2E.Droid.Services;

/// <summary>Текущий сеанс официального сайта: Pinia store «auth», persist.token.access_token.</summary>
public static class LibSocialBrowserSession
{
    public const int MaximumRawBytes = 1024 * 1024;
    public const int MaximumTokenBytes = 64 * 1024;
    private const string InvalidResult = "__E2E_LIBSOCIAL_INVALID_SESSION__";
    private const string OriginPlaceholder = "__EXPECTED_ORIGIN__";

    // vendor-BIL8br8z.js: persisted key = store.$id; main-UZpvy84b.js подключает plugin без собственного prefix.
    // common-DzPzQWaG.js: auth store сохраняет token. Читаем только его ключ, без обхода storage/форм/cookies.
    public const string CaptureScriptTemplate = """
        (() => {
            if (location.origin !== __EXPECTED_ORIGIN__) return null;
            const invalid = '__E2E_LIBSOCIAL_INVALID_SESSION__';
            try {
                const path = decodeURIComponent(location.pathname).toLowerCase();
                if (/^\/(?:ru\/front\/)?auth(?:\/|$)/u.test(path)) return null;
                const raw = localStorage.getItem('auth');
                if (raw === null || raw === '') return null;
                if (typeof raw !== 'string' || raw.length > 1048576 || new TextEncoder().encode(raw).length > 1048576) return invalid;
                const auth = JSON.parse(raw);
                if (auth === null) return null;
                if (typeof auth !== 'object' || Array.isArray(auth)) return invalid;
                if (auth.token === null || auth.token === undefined) return null;
                if (typeof auth.token !== 'object' || Array.isArray(auth.token)) return invalid;
                const token = auth.token.access_token;
                if (token === null || token === undefined || token === '') return null;
                if (typeof token !== 'string' || token.length > 65536 || new TextEncoder().encode(token).length > 65536
                    || /[\s\u0000-\u001f\u007f-\u009f"<>\\]/u.test(token)) return invalid;
                return token;
            } catch {
                return invalid;
            }
        })()
        """;

    public static Uri StartUri(string host, SiteMirrorRoute mirror = null)
        => new(CaptureOrigin(host, mirror), "/ru/front/auth");

    public static string CreateCaptureScript(string host, SiteMirrorRoute mirror = null)
    {
        var origin = CaptureOrigin(host, mirror);
        return CaptureScriptTemplate.Replace(OriginPlaceholder, JsonSerializer.Serialize(origin.GetLeftPart(UriPartial.Authority)), StringComparison.Ordinal);
    }

    public static bool CanCapturePage(Uri uri, string host, SiteMirrorRoute mirror = null)
    {
        if (uri is not { IsAbsoluteUri: true, Scheme: "https" } || uri.UserInfo.Length != 0) return false;
        try
        {
            if (!SiteMirrorRoute.SameOrigin(uri, CaptureOrigin(host, mirror))) return false;
            var path = Uri.UnescapeDataString(uri.AbsolutePath).TrimEnd('/');
            return !path.Equals("/ru/front/auth", StringComparison.OrdinalIgnoreCase)
                && !path.StartsWith("/ru/front/auth/", StringComparison.OrdinalIgnoreCase)
                && !path.Equals("/auth", StringComparison.OrdinalIgnoreCase)
                && !path.StartsWith("/auth/", StringComparison.OrdinalIgnoreCase);
        }
        catch (UriFormatException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>MAUI может вернуть строку напрямую либо как JSON-строку. Ни одно ошибочное значение не включается в исключение.</summary>
    public static string ParseCaptureResult(string result)
    {
        if (result == null) return null;
        if (result.Length > MaximumRawBytes || Encoding.UTF8.GetByteCount(result) > MaximumRawBytes) throw InvalidSession();
        var value = result.Trim();
        if (value is "" or "null") return null;
        string token;
        if (value.StartsWith('"'))
        {
            try { token = JsonSerializer.Deserialize<string>(value); }
            catch (JsonException) { throw InvalidSession(); }
        }
        else
        {
            if (value.StartsWith('{') || value.StartsWith('[') || value is "true" or "false"
                || decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) throw InvalidSession();
            token = result;
        }
        if (token is null or "" or "null") return null;
        if (token == InvalidResult || token.Length > MaximumTokenBytes || Encoding.UTF8.GetByteCount(token) > MaximumTokenBytes
            || token.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) || character is '"' or '<' or '>' or '\\'))
            throw InvalidSession();
        return token;
    }

    private static void ValidateHost(string host)
    {
        // Только точные канонические домены; URL, userinfo, порт, путь и произвольное зеркало здесь недопустимы.
        if (!IsSupportedHost(host))
            throw new InvalidOperationException("Этот адрес не поддерживает браузерный вход LibSocial.");
    }
    private static Uri CaptureOrigin(string host, SiteMirrorRoute mirror)
    {
        ValidateHost(host);
        var origin = new Uri("https://" + host);
        if (mirror == null) return origin;
        if (!mirror.TrustCredentials)
            throw new InvalidOperationException("Для входа через выбранное зеркало включите «Разрешить вход на зеркало» в разделе «Зеркала сайтов» или отключите зеркало.");
        if (!SiteMirrorRoute.SameOrigin(mirror.CanonicalOrigin, origin))
            throw new InvalidOperationException("Выбранное зеркало относится к другому сайту. Проверьте раздел «Зеркала сайтов».");
        // Только точный адрес явно выбранного доверенного зеркала. Список сайтов/API не расширяется.
        return mirror.MirrorOrigin;
    }
    private static bool IsSupportedHost(string host)
        => !string.IsNullOrEmpty(host) && host == host.ToLowerInvariant() && LibSocialOAuth.Supports(host);
    private static InvalidOperationException InvalidSession()
        => new("Не удалось прочитать текущий сеанс LibSocial. Завершите вход на сайте и повторите захват.");
}
