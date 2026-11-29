using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Elib2Ebook.DomainServices.Configs;

/// <summary>Снимок браузера. Каждый секрет привязан к точному HTTPS-origin, без wildcard и переноса между доменами.</summary>
public sealed record BrowserSiteSession
{
    public const string Kind = "browser";
    public const int MaximumJsonBytes = 128 * 1024;
    public const int MaximumScopes = 16;
    public const int MaximumCookieLength = 16 * 1024;
    public const int MaximumHeaderLength = 8 * 1024;
    public const int MaximumUserAgentLength = 1024;
    public static readonly IReadOnlyList<string> AllowedHeaders = Array.AsReadOnly(new[]
    {
        "Authorization", "auth-token", "access-token", "Session-Id", "X-Auth-Token", "X-CSRF-Token", "X-XSRF-Token", "Token"
    });
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public int Version { get; init; } = 1;
    public string SiteOrigin { get; init; }
    public string UserAgent { get; init; }
    public IReadOnlyList<BrowserSessionScope> Scopes { get; init; } = [];

    public string Serialize()
    {
        var json = JsonSerializer.Serialize(Normalize(), JsonOptions);
        if (Encoding.UTF8.GetByteCount(json) > MaximumJsonBytes) throw InvalidSession();
        return json;
    }

    public static BrowserSiteSession Deserialize(string json)
    {
        if (string.IsNullOrEmpty(json) || json.Length > MaximumJsonBytes || Encoding.UTF8.GetByteCount(json) > MaximumJsonBytes)
            throw InvalidSession();
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            CheckObject(root, "version", "siteOrigin", "userAgent", "scopes");
            if (!root.TryGetProperty("version", out var version) || !version.TryGetInt32(out var number)
                || !root.TryGetProperty("scopes", out var scopes) || scopes.ValueKind != JsonValueKind.Array
                || scopes.GetArrayLength() > MaximumScopes) throw InvalidSession();
            var entries = new List<BrowserSessionScope>();
            foreach (var scope in scopes.EnumerateArray())
            {
                CheckObject(scope, "origin", "cookie", "headers");
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (scope.TryGetProperty("headers", out var values) && values.ValueKind != JsonValueKind.Null)
                {
                    if (values.ValueKind != JsonValueKind.Object) throw InvalidSession();
                    foreach (var header in values.EnumerateObject())
                        if (header.Value.ValueKind != JsonValueKind.String || !headers.TryAdd(header.Name, header.Value.GetString()))
                            throw InvalidSession();
                }
                entries.Add(new() { Origin = ReadString(scope, "origin"), Cookie = ReadString(scope, "cookie"), Headers = headers });
            }
            return new BrowserSiteSession
            {
                Version = number, SiteOrigin = ReadString(root, "siteOrigin"), UserAgent = ReadString(root, "userAgent"), Scopes = entries
            }.Normalize();
        }
        catch (JsonException) { throw InvalidSession(); }
        catch (InvalidOperationException) { throw InvalidSession(); }
    }

    public static BrowserSiteSession FromSiteAuthSession(SiteAuthSession session)
    {
        if (session?.Kind != Kind) return null;
        var snapshot = Deserialize(session.AccessToken);
        if (!NormalizeHost(new Uri(snapshot.SiteOrigin).IdnHost).Equals(NormalizeHost(session.Host), StringComparison.OrdinalIgnoreCase))
            throw InvalidSession();
        return snapshot;
    }

    /// <summary>Изолирует кэш по снимку входа; значения cookie/токенов в пути и журнал не попадают.</summary>
    public string GetCacheKey() => "browser-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Serialize()))).ToLowerInvariant();

    public override string ToString() => "BrowserSiteSession { данные входа скрыты }";

    internal static string NormalizeOrigin(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 2048 || value.Any(char.IsControl)
            || value.Contains('\\') || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0
            || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath != "/"
            || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            throw InvalidSession();
        return uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
    }

    internal static bool IsSensitiveHeader(string name) => AllowedHeaders.Contains(name, StringComparer.OrdinalIgnoreCase);

    internal static IReadOnlyList<KeyValuePair<string, string>> ParseCookies(string header)
    {
        if (string.IsNullOrEmpty(header)) return [];
        CheckValue(header, MaximumCookieLength);
        var result = new List<KeyValuePair<string, string>>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in header.Split(';'))
        {
            var part = raw.Trim();
            var separator = part.IndexOf('=');
            if (separator <= 0 || result.Count >= 128) throw InvalidSession();
            var name = part[..separator];
            var value = part[(separator + 1)..];
            if (name.StartsWith('$') || name.Any(c => !char.IsAsciiLetterOrDigit(c) && !"!#$%&'*+-.^_`|~".Contains(c))
                || !names.Add(name) || value.Any(c => c < 0x21 || c > 0x7e || c is '"' or ',' or ';' or '\\'))
                throw InvalidSession();
            result.Add(new(name, value));
        }
        return result;
    }

    private BrowserSiteSession Normalize()
    {
        if (Version != 1 || Scopes == null || Scopes.Count is < 1 or > MaximumScopes) throw InvalidSession();
        var primary = NormalizeOrigin(SiteOrigin);
        if (UserAgent != null) CheckValue(UserAgent, MaximumUserAgentLength);
        var origins = new HashSet<string>(StringComparer.Ordinal);
        var scopes = new List<BrowserSessionScope>();
        foreach (var scope in Scopes)
        {
            if (scope == null) throw InvalidSession();
            var origin = NormalizeOrigin(scope.Origin);
            if (!origins.Add(origin) || scope.Headers?.Count > AllowedHeaders.Count) throw InvalidSession();
            var headers = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in scope.Headers ?? new Dictionary<string, string>())
            {
                var name = AllowedHeaders.FirstOrDefault(allowed => allowed.Equals(pair.Key, StringComparison.OrdinalIgnoreCase));
                if (name == null || !headers.TryAdd(name, pair.Value)) throw InvalidSession();
                CheckValue(pair.Value, MaximumHeaderLength);
            }
            var cookies = ParseCookies(scope.Cookie);
            scopes.Add(new()
            {
                Origin = origin, Headers = headers,
                Cookie = cookies.Count == 0 ? null : string.Join("; ", cookies.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value))
            });
        }
        if (!origins.Contains(primary) || !scopes.Any(scope => !string.IsNullOrEmpty(scope.Cookie) || scope.Headers.Count != 0))
            throw InvalidSession();
        return this with { SiteOrigin = primary, Scopes = scopes.OrderBy(scope => scope.Origin, StringComparer.Ordinal).ToArray() };
    }

    private static void CheckValue(string value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximum || value.Any(c => c < 0x20 || c > 0x7e))
            throw InvalidSession();
    }

    private static void CheckObject(JsonElement value, params string[] allowed)
    {
        if (value.ValueKind != JsonValueKind.Object) throw InvalidSession();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (!allowed.Contains(field.Name, StringComparer.Ordinal) || !names.Add(field.Name)) throw InvalidSession();
    }

    private static string ReadString(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw InvalidSession();
        return value.GetString();
    }
    private static string NormalizeHost(string host) => host?.StartsWith("www.", StringComparison.OrdinalIgnoreCase) == true ? host[4..] : host ?? "";
    private static InvalidOperationException InvalidSession() => new("Сохранённый браузерный сеанс некорректен. Откройте сайт и перехватите сеанс заново.");
}

public sealed record BrowserSessionScope
{
    public string Origin { get; init; }
    public string Cookie { get; init; }
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
    public override string ToString() => "BrowserSessionScope { данные входа скрыты }";
}
