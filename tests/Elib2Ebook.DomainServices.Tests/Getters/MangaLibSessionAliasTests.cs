using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.LibSocial;
using Elib2Ebook.ExternalServices.LibSocial.Getters;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class MangaLibSessionAliasTests
{
    [Fact]
    public void MatchingTokenHostDoesNotAuthorizeAnUnknownSite()
        => Assert.False(LibSocialOAuth.MatchesSession(new("libsocial", "token", "unknown.example"), new("https://unknown.example")));

    [Theory]
    [InlineData("mangalib.me", true)]
    [InlineData("mangalib.org", false)]
    public async Task VerifiedMangaLibTokenCanUseOtherOfficialDomainAtSameApi(string savedHost, bool orgGetter)
    {
        var session = new SiteAuthSession("libsocial", "private-token", savedHost);
        var target = new Uri(orgGetter ? "https://mangalib.org" : "https://mangalib.me");
        Assert.False(session.Matches("libsocial", target)); // Общий origin-контракт не расширяется.
        Assert.True(LibSocialOAuth.MatchesSession(session, target));
        var handler = new AfAuditSupport.Handler(request =>
        {
            Assert.Equal("https://api.cdnlibs.org/api/auth/me", request.RequestUri.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization.Scheme);
            Assert.Equal("private-token", request.Headers.Authorization.Parameter);
            Assert.Equal("1", Assert.Single(request.Headers.GetValues("Site-Id")));
            Assert.Equal(target, request.Headers.Referrer);
            Assert.Equal("application/json", Assert.Single(request.Headers.Accept).MediaType);
            return new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":{\"id\":42}}", System.Text.Encoding.UTF8, "application/json")
            };
        });
        using var config = AfAuditSupport.Config(handler, new Options { SiteSession = session });
        using MangaLibGetter getter = orgGetter ? new MangaLibOrgGetter(config) : new MangaLibGetter(config);
        await getter.Init();
        await getter.Authorize();
        Assert.Equal(1, handler.Calls);
        Assert.Equal("private-token", config.Client.DefaultRequestHeaders.Authorization.Parameter);
        Assert.Equal(target, config.Client.DefaultRequestHeaders.Referrer);
        Assert.Contains(config.Client.DefaultRequestHeaders.Accept, value => value.MediaType == "text/html");
    }

    [Theory]
    [InlineData(401, "{\"message\":\"Вы не авторизованы\"}")]
    [InlineData(403, "<html>Access denied</html>")]
    [InlineData(200, "{\"data\":[{\"id\":42,\"title\":\"Public book\"}]}")]
    public async Task UnconfirmedSessionNeverBecomesDefaultAuthorization(int status, string body)
    {
        var handler = new AfAuditSupport.Handler(_ => new((System.Net.HttpStatusCode)status)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, status == 403 ? "text/html" : "application/json")
        });
        using var config = AfAuditSupport.Config(handler, new Options { SiteSession = new("libsocial", "private-token", "mangalib.me") });
        using var getter = new MangaLibGetter(config);
        await getter.Init();
        await Assert.ThrowsAsync<InvalidOperationException>(getter.Authorize);
        Assert.Equal(1, handler.Calls);
        Assert.Null(config.Client.DefaultRequestHeaders.Authorization);
    }

    [Theory]
    [InlineData("ranobelib.me", "libsocial", "token")]
    [InlineData("hentailib.me", "libsocial", "token")]
    [InlineData("mangalib.me.evil.example", "libsocial", "token")]
    [InlineData("mangalib.me", "browser", "token")]
    [InlineData("mangalib.me", "libsocial", "bad\r\ntoken")]
    public async Task OtherSitesAndGenericCookiesNeverGainMangaLibAliasPermission(string savedHost, string kind, string token)
    {
        var session = new SiteAuthSession(kind, token, savedHost);
        Assert.False(LibSocialOAuth.MatchesSession(session, new Uri("https://mangalib.org")));
        var handler = new AfAuditSupport.Handler(_ => throw new InvalidOperationException("Сетевого запроса быть не должно"));
        using var config = AfAuditSupport.Config(handler, new Options { SiteSession = session });
        using var getter = new MangaLibOrgGetter(config);
        await Assert.ThrowsAsync<InvalidOperationException>(getter.Authorize);
        Assert.Equal(0, handler.Calls);
    }
}
