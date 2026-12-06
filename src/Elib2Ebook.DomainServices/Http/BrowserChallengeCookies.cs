using System.Net;
using Elib2Ebook.DomainServices.Configs;

namespace Elib2Ebook.DomainServices.Http;

/// <summary>Копирование cookies ручной проверки без расширения origin или Path.</summary>
public static class BrowserChallengeCookies
{
    public static void ValidateOrigin(Uri origin)
    {
        if (origin is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true }
            || origin.UserInfo.Length != 0 || origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0)
            throw new InvalidOperationException("Ручная проверка требует точный HTTPS-адрес сайта.");
    }

    public static Cookie Copy(Cookie cookie) => new(cookie.Name, cookie.Value, cookie.Path)
    {
        Secure = cookie.Secure, HttpOnly = cookie.HttpOnly, Expires = cookie.Expires,
        Expired = cookie.Expired, Discard = cookie.Discard
    };

    public static IReadOnlyList<Cookie> Snapshot(CookieContainer jar, Uri origin)
    {
        ValidateOrigin(origin);
        return jar.GetAllCookies().Cast<Cookie>()
            .Where(cookie => !cookie.Expired && cookie.Domain.TrimStart('.').Equals(origin.IdnHost, StringComparison.OrdinalIgnoreCase))
            .Select(Copy).ToArray();
    }

    public static CookieContainer ValidateAndCopy(Uri origin, IReadOnlyList<Cookie> cookies)
    {
        ValidateOrigin(origin);
        if (cookies == null || cookies.Count > 128)
            throw new InvalidOperationException("Сайт вернул некорректный сеанс ручной проверки.");
        var jar = new CookieContainer(128, 128, BrowserSiteSession.MaximumCookieLength);
        var keys = new HashSet<(string, string)>();
        foreach (var cookie in cookies)
        {
            if (cookie == null || string.IsNullOrEmpty(cookie.Path) || !cookie.Path.StartsWith('/')
                || cookie.Path.Any(char.IsControl) || cookie.Path.Contains(';')
                || cookie.Domain.Length != 0 && !cookie.Domain.TrimStart('.').Equals(origin.IdnHost, StringComparison.OrdinalIgnoreCase)
                || !keys.Add((cookie.Name, cookie.Path)))
                throw new InvalidOperationException("Сайт вернул некорректный сеанс ручной проверки.");
            try { jar.Add(origin, Copy(cookie)); }
            catch (CookieException) { throw new InvalidOperationException("Сайт вернул некорректный сеанс ручной проверки."); }
        }
        if (jar.GetAllCookies().Cast<Cookie>().Sum(cookie => cookie.Name.Length + cookie.Value.Length) > BrowserSiteSession.MaximumCookieLength)
            throw new InvalidOperationException("Сеанс ручной проверки слишком велик.");
        return jar;
    }

    public static void Replace(CookieContainer target, Uri origin, CookieContainer validated)
    {
        // Вызывается только пока getter ждёт пользователя: в этом задании нет HTTP-запроса.
        foreach (Cookie cookie in target.GetAllCookies())
            if (cookie.Domain.TrimStart('.').Equals(origin.IdnHost, StringComparison.OrdinalIgnoreCase)) cookie.Expired = true;
        foreach (Cookie cookie in validated.GetAllCookies()) target.Add(origin, Copy(cookie));
    }
}
