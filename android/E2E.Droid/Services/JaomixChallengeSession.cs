using System.Net;
using Elib2Ebook.DomainServices.Http;

namespace E2E.Droid.Services;

/// <summary>
/// WebView не раскрывает Path/HttpOnly из Cookie header. Не расширяем неизвестные cookie на корень
/// и не перезаписываем браузерный вход другого задания. Проверка владельца аккаунта сайтом здесь не заявляется.
/// </summary>
public sealed class JaomixChallengeSession
{
    private readonly CookieContainer _initial;
    public Uri ChapterUri { get; }
    public Uri Origin { get; }

    public JaomixChallengeSession(Uri chapterUri, IReadOnlyList<Cookie> cookies)
    {
        if (chapterUri is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, IdnHost: "jaomix.ru" }
            || chapterUri.UserInfo.Length != 0 || chapterUri.AbsolutePath == "/")
            throw new InvalidOperationException("Нельзя открыть ручную проверку для этого адреса.");
        ChapterUri = chapterUri;
        Origin = new Uri(chapterUri.GetLeftPart(UriPartial.Authority));
        _initial = BrowserChallengeCookies.ValidateAndCopy(Origin, cookies);
    }

    /// <summary>Разрешаем seed только пустого браузера; несовпадающий вход не затираем.</summary>
    public bool NeedsSeed(Func<Uri, string> readCookies)
    {
        var probes = new[] { Origin, ChapterUri }.Concat(_initial.GetAllCookies().Cast<Cookie>()
            .Select(cookie => new Uri(Origin, cookie.Path))).Distinct().ToArray();
        var captured = probes.Select(uri => (Uri: uri, Cookies: Parse(readCookies(uri)))).ToArray();
        if (captured.All(pair => pair.Cookies.Count == 0)) return true;
        foreach (var pair in captured)
        {
            var expected = _initial.GetCookies(pair.Uri).Cast<Cookie>().Select(cookie => new KeyValuePair<string, string>(cookie.Name, cookie.Value));
            if (!Canonical(expected).SequenceEqual(Canonical(pair.Cookies)))
                throw new InvalidOperationException("В браузере другой сеанс Jaomix. Выберите соответствующий вход и запустите загрузку заново.");
        }
        return false;
    }

    public IReadOnlyList<Cookie> SeedCookies => BrowserChallengeCookies.Snapshot(_initial, Origin);

    public bool AllowsPage(Uri uri) => IsSite(uri) && !IsAccountPath(uri)
        && uri.AbsolutePath.TrimEnd('/') == ChapterUri.AbsolutePath.TrimEnd('/');

    public static bool AllowsResource(Uri uri)
    {
        if (uri is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true } || uri.UserInfo.Length != 0) return false;
        if (IsSite(uri)) return !IsAccountPath(uri);
        // Ручной виджет hCaptcha/reCAPTCHA сам загружает свои ресурсы. Не решаем и не отправляем ответ за пользователя.
        return uri.IdnHost == "hcaptcha.com" || uri.IdnHost.EndsWith(".hcaptcha.com", StringComparison.Ordinal)
            || uri.IdnHost == "www.google.com" && uri.AbsolutePath.StartsWith("/recaptcha/", StringComparison.Ordinal)
            || uri.IdnHost == "www.gstatic.com" && uri.AbsolutePath.StartsWith("/recaptcha/", StringComparison.Ordinal);
    }

    public IReadOnlyList<Cookie> Complete(Uri currentUri, string cookieHeader, Func<Uri, string> readCookies = null)
    {
        if (!AllowsPage(currentUri)) throw new InvalidOperationException("Вернитесь на остановленную главу Jaomix.");
        var captured = Parse(cookieHeader);
        var result = BrowserChallengeCookies.Snapshot(_initial, Origin).ToList();
        var visible = _initial.GetCookies(ChapterUri).Cast<Cookie>().ToArray();
        foreach (var name in captured.Select(pair => pair.Key).Concat(visible.Select(cookie => cookie.Name)).Distinct())
        {
            var old = visible.Where(cookie => cookie.Name == name).ToArray();
            var fresh = captured.Where(pair => pair.Key == name).ToArray();
            if (old.Length > 1 || fresh.Length > 1)
            {
                // Header не позволяет надёжно сопоставить изменённые одноимённые cookies разных Path.
                if (!Canonical(old.Select(cookie => new KeyValuePair<string, string>(cookie.Name, cookie.Value)))
                    .SequenceEqual(Canonical(fresh)))
                    throw new InvalidOperationException("Сайт изменил неоднозначный сеанс. Отмените загрузку и войдите заново.");
                continue;
            }
            if (old.Length == 1) result.RemoveAll(cookie => cookie.Name == name && cookie.Path == old[0].Path);
            if (fresh.Length == 0) continue;
            // Корень/родитель допустим только при фактической видимости того же cookie на этом пути.
            // Без такого доказательства новый cookie ограничен остановленной главой.
            var next = old.Length == 1 ? BrowserChallengeCookies.Copy(old[0]) : new Cookie(name, fresh[0].Value,
                VisiblePath(name, fresh[0].Value, readCookies))
                { Secure = true, HttpOnly = true };
            next.Value = fresh[0].Value;
            result.Add(next);
        }
        return BrowserChallengeCookies.Snapshot(BrowserChallengeCookies.ValidateAndCopy(Origin, result), Origin);
    }

    private string VisiblePath(string name, string value, Func<Uri, string> readCookies)
    {
        if (readCookies == null) return ChapterUri.AbsolutePath;
        var path = "/";
        foreach (var segment in ChapterUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Prepend(""))
        {
            if (segment.Length != 0) path += segment + "/";
            if (path.Length > ChapterUri.AbsolutePath.Length) break;
            var matching = Parse(readCookies(new Uri(Origin, path))).Where(pair => pair.Key == name).ToArray();
            if (matching.Length == 1 && matching[0].Value == value) return path;
        }
        return ChapterUri.AbsolutePath;
    }

    private static bool IsSite(Uri uri) => uri is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, IdnHost: "jaomix.ru" }
        && uri.UserInfo.Length == 0;

    private static bool IsAccountPath(Uri uri)
    {
        var path = Uri.UnescapeDataString(uri.AbsolutePath).ToLowerInvariant();
        var value = path + Uri.UnescapeDataString(uri.Query).ToLowerInvariant();
        if (path.StartsWith("/wp-admin/", StringComparison.Ordinal) && path != "/wp-admin/admin-ajax.php") return true;
        return new[] { "wp-login", "login", "logout", "signin", "signout", "register", "account", "profile", "auth" }
            .Any(value.Contains);
    }

    private static IReadOnlyList<KeyValuePair<string, string>> Parse(string header)
    {
        if (string.IsNullOrEmpty(header)) return [];
        if (header.Length > 16 * 1024 || header.Any(char.IsControl)) throw InvalidCookies();
        var pairs = new List<KeyValuePair<string, string>>();
        foreach (var part in header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0) throw InvalidCookies();
            var name = part[..separator];
            var value = part[(separator + 1)..];
            try { _ = new Cookie(name, value); }
            catch (CookieException) { throw InvalidCookies(); }
            pairs.Add(new(name, value));
        }
        return pairs;
    }

    private static IEnumerable<string> Canonical(IEnumerable<KeyValuePair<string, string>> pairs)
        => pairs.Select(pair => pair.Key + "=" + pair.Value).Order(StringComparer.Ordinal);
    private static InvalidOperationException InvalidCookies() => new("Сайт вернул некорректный сеанс ручной проверки.");
    public override string ToString() => "JaomixChallengeSession { данные входа скрыты }";
}
