namespace Elib2Ebook.DomainServices.Configs;

public sealed record SiteMirrorBinding(string Id, string CanonicalOrigin, string MirrorOrigin,
    bool Active = false, bool TrustCredentials = false);

/// <summary>Неизменяемый выбор зеркала на время одного задания.</summary>
public sealed record SiteMirrorRoute
{
    public Uri OriginalOrigin { get; }
    public Uri CanonicalOrigin { get; }
    public Uri MirrorOrigin { get; }
    public bool TrustCredentials { get; }

    public SiteMirrorRoute(Uri originalOrigin, Uri canonicalOrigin, Uri mirrorOrigin, bool trustCredentials)
    {
        OriginalOrigin = Origin(originalOrigin);
        CanonicalOrigin = Origin(canonicalOrigin);
        MirrorOrigin = Origin(mirrorOrigin);
        if (MirrorOrigin.Scheme != "https") throw new ArgumentException("Для зеркала нужен адрес HTTPS.");
        if (SameOrigin(CanonicalOrigin, MirrorOrigin)) throw new ArgumentException("Зеркало должно отличаться от основного адреса.");
        TrustCredentials = trustCredentials;
    }

    public Uri Rewrite(Uri uri) => SameOrigin(uri, CanonicalOrigin) ? AtOrigin(uri, MirrorOrigin) : uri;
    public Uri Canonicalize(Uri uri) => SameOrigin(uri, MirrorOrigin) || SameOrigin(uri, OriginalOrigin) ? AtOrigin(uri, CanonicalOrigin) : uri;

    public static Uri Origin(Uri uri)
    {
        if (uri?.IsAbsoluteUri != true || uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException("Нужен адрес сайта HTTP/HTTPS без логина и пароля.");
        return new Uri(uri.GetLeftPart(UriPartial.Authority));
    }
    public static bool SameOrigin(Uri a, Uri b) => a?.IsAbsoluteUri == true && b?.IsAbsoluteUri == true &&
        a.Scheme == b.Scheme && a.IdnHost.Equals(b.IdnHost, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port;
    public static Uri AtOrigin(Uri uri, Uri origin)
        => new UriBuilder(uri) { Scheme = origin.Scheme, Host = origin.IdnHost, Port = origin.IsDefaultPort ? -1 : origin.Port,
            UserName = "", Password = "" }.Uri;
}

/// <summary>Только явно добавленные связи; сходство доменов не считается доказательством совместимости.</summary>
public sealed class SiteMirrorRegistry
{
    public static SiteMirrorRegistry Shared { get; } = new();
    private readonly object _sync = new();
    private SiteMirrorBinding[] _bindings = [];
    public IReadOnlyList<SiteMirrorBinding> Bindings { get { lock (_sync) return _bindings.ToArray(); } }

    public void ReplaceBindings(IEnumerable<SiteMirrorBinding> bindings)
    {
        var values = bindings.Select(binding =>
        {
            ArgumentNullException.ThrowIfNull(binding);
            if (string.IsNullOrWhiteSpace(binding.Id)) throw new ArgumentException("Не задан идентификатор зеркала.");
            var route = new SiteMirrorRoute(new Uri(binding.CanonicalOrigin), new Uri(binding.CanonicalOrigin), new Uri(binding.MirrorOrigin), binding.TrustCredentials);
            return binding with { CanonicalOrigin = route.CanonicalOrigin.AbsoluteUri, MirrorOrigin = route.MirrorOrigin.AbsoluteUri };
        }).ToArray();
        if (values.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != values.Length
            || values.Select(x => x.MirrorOrigin).Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Length
            || values.Any(x => values.Any(y => y.CanonicalOrigin.Equals(x.MirrorOrigin, StringComparison.OrdinalIgnoreCase)))
            || values.Where(x => x.Active).GroupBy(x => x.CanonicalOrigin, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            throw new ArgumentException("Зеркало нельзя привязать к нескольким сайтам или сделать несколько адресов активными для одного сайта.");
        lock (_sync) _bindings = values;
        foreach (var binding in values)
            SiteRequestPolicy.Shared.RegisterSiteAlias(new Uri(binding.CanonicalOrigin), new Uri(binding.MirrorOrigin));
    }

    public Uri Canonicalize(Uri uri)
    {
        if (uri?.IsAbsoluteUri != true) return uri;
        lock (_sync)
        {
            var binding = _bindings.FirstOrDefault(x => SiteMirrorRoute.SameOrigin(uri, new Uri(x.MirrorOrigin)));
            return binding == null ? uri : SiteMirrorRoute.AtOrigin(uri, new Uri(binding.CanonicalOrigin));
        }
    }

    public SiteMirrorRoute Resolve(Uri uri)
    {
        if (uri?.IsAbsoluteUri != true) return null;
        lock (_sync)
        {
            var binding = _bindings.FirstOrDefault(x => SiteMirrorRoute.SameOrigin(uri, new Uri(x.MirrorOrigin)))
                          ?? _bindings.FirstOrDefault(x => x.Active && SiteMirrorRoute.SameOrigin(uri, new Uri(x.CanonicalOrigin)));
            return binding == null ? null : new SiteMirrorRoute(uri, new Uri(binding.CanonicalOrigin), new Uri(binding.MirrorOrigin), binding.TrustCredentials);
        }
    }
}
