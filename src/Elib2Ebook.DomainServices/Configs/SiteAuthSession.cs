namespace Elib2Ebook.DomainServices.Configs;

public sealed record SiteAuthSession(string Kind, string AccessToken, string Host)
{
    public bool Matches(string kind, Uri site) => Kind == kind && Normalize(site.IdnHost).Equals(Normalize(Host), StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(AccessToken) && !AccessToken.Any(char.IsControl);
    private static string Normalize(string host) => host?.StartsWith("www.", StringComparison.OrdinalIgnoreCase) == true ? host[4..] : host ?? "";
    public override string ToString() => "SiteAuthSession { токен скрыт }";
}
