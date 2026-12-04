using System.Net;
using System.Reflection;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elib2Ebook.DomainServices.Tests.Configs;

public class BrowserChallengeCookieTests
{
    private static readonly Uri Origin = new("https://jaomix.ru/");

    [Fact]
    public void OrdinaryJarIsUpdatedInSameClientAndCookieSnapshotsAreCloned()
    {
        using var client = new HttpClient();
        var jar = new CookieContainer();
        jar.Add(Origin, new Cookie("sid", "initial", "/test/") { Secure = true, HttpOnly = true });
        jar.Add(new Uri("https://other.test/"), new Cookie("elsewhere", "retain", "/"));
        using var config = new BookGetterConfig(new Options(), client, jar, null, NullLogger.Instance);
        var snapshot = config.GetBrowserChallengeCookies(Origin);
        Assert.Single(snapshot);
        snapshot[0].Value = "edited-copy";
        Assert.Equal("initial", jar.GetCookies(new Uri(Origin, "/test/"))["sid"].Value);
        config.ApplyBrowserChallengeCookies(Origin, [new("clearance", "manual", "/test/chapter/") { Secure = true }]);
        Assert.Same(client, config.Client);
        Assert.Null(jar.GetCookies(new Uri(Origin, "/test/"))["sid"]);
        Assert.Empty(jar.GetCookies(Origin));
        Assert.Equal("manual", jar.GetCookies(new Uri(Origin, "/test/chapter/"))["clearance"].Value);
        Assert.Empty(jar.GetCookies(new Uri("https://sub.jaomix.ru/test/chapter/")));
        Assert.Equal("retain", jar.GetCookies(new Uri("https://other.test/"))["elsewhere"].Value);
    }

    [Fact]
    public async Task BrowserJarReplacementIsVisibleToExistingHandlerAndPreservesHeader()
    {
        var saved = new BrowserSiteSession { SiteOrigin = Origin.GetLeftPart(UriPartial.Authority),
            Scopes = [new BrowserSessionScope { Origin = Origin.GetLeftPart(UriPartial.Authority), Cookie = "sid=initial",
                Headers = new Dictionary<string, string> { ["X-CSRF-Token"] = "synthetic-token" } }] };
        using var config = new BookGetterConfig(new Options { SiteSession = new("browser", saved.Serialize(), "jaomix.ru") },
            new HttpClient(), new CookieContainer(), null, NullLogger.Instance);
        config.GetBrowserChallengeCookies(Origin); // Инициализируем тот же state, которым будет владеть handler.
        var state = typeof(BookGetterConfig).GetField("_browserSessionState", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(config);
        var handler = (BrowserSessionHandler)Activator.CreateInstance(typeof(BrowserSessionHandler), BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null, args: [state], culture: null);
        var observed = new List<string>();
        handler.InnerHandler = new Capture(request =>
        {
            observed.Add(request.Headers.TryGetValues("Cookie", out var values) ? string.Join(";", values) : "");
            Assert.Equal("synthetic-token", request.Headers.GetValues("X-CSRF-Token").Single());
        });
        using var client = new HttpClient(handler);
        using var before = await client.GetAsync(new Uri(Origin, "/test/chapter/"));
        config.ApplyBrowserChallengeCookies(Origin, [new("clearance", "solved", "/test/chapter/") { Secure = true }]);
        using var after = await client.GetAsync(new Uri(Origin, "/test/chapter/"));
        using var outside = await client.GetAsync(new Uri(Origin, "/other/"));
        Assert.Equal(["sid=initial", "clearance=solved", ""], observed);
        Assert.Contains("sid=initial", config.Options.SiteSession.AccessToken); // Сохранённый вход не переписывается.
    }

    [Fact]
    public void RejectsForeignOriginsDomainsAndInvalidCookiesBeforeChangingState()
    {
        using var config = new BookGetterConfig(new Options(), new HttpClient(), new CookieContainer(), null, NullLogger.Instance);
        config.CookieContainer.Add(Origin, new Cookie("sid", "keep", "/"));
        Assert.Throws<InvalidOperationException>(() => config.GetBrowserChallengeCookies(new("https://other.test/")));
        Assert.Throws<InvalidOperationException>(() => config.GetBrowserChallengeCookies(new("https://jaomix.ru/path/")));
        Assert.Throws<InvalidOperationException>(() => config.GetBrowserChallengeCookies(new("http://jaomix.ru/")));
        Assert.Throws<InvalidOperationException>(() => config.ApplyBrowserChallengeCookies(Origin,
            [new Cookie("sid", "changed", "/", "other.test")]));
        Assert.Equal("keep", config.CookieContainer.GetCookies(Origin)["sid"].Value);
    }

    [Fact]
    public void ExistingDifferentBrowserAccountOriginCannotBeRebound()
    {
        var snapshot = new BrowserSiteSession { SiteOrigin = "https://other.test", Scopes = [new BrowserSessionScope { Origin = "https://other.test", Cookie = "sid=private" }] };
        using var config = new BookGetterConfig(new Options { SiteSession = new("browser", snapshot.Serialize(), "other.test") },
            new HttpClient(), new CookieContainer(), null, NullLogger.Instance);
        Assert.Throws<InvalidOperationException>(() => config.GetBrowserChallengeCookies(Origin));
        Assert.Throws<InvalidOperationException>(() => config.ApplyBrowserChallengeCookies(Origin, []));
    }

    private sealed class Capture(Action<HttpRequestMessage> inspect) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            inspect(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
        }
    }
}
