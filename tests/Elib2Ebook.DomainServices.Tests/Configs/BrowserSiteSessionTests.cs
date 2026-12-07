using System.Net;
using System.Text.Json;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Http;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.DomainServices.Tests.Configs;

public sealed class BrowserSiteSessionTests
{
    private const string Site = "https://books.example";
    private const string Api = "https://api.books.example";
    private static BrowserSiteSession Snapshot() => new()
    {
        SiteOrigin = Site, UserAgent = "Browser/1.0",
        Scopes =
        [
            new() { Origin = Site, Cookie = "sid=private-cookie; empty=", Headers = new Dictionary<string, string> { ["X-CSRF-Token"] = "private-csrf" } },
            new() { Origin = Api, Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer private-api", ["auth-token"] = "private-auth" } }
        ]
    };

    [Fact]
    public void RoundTripNormalizesAndBindsSnapshotToSelectedSite()
    {
        var original = Snapshot();
        var parsed = BrowserSiteSession.FromSiteAuthSession(new("browser", original.Serialize(), "www.books.example"));
        Assert.Equal(Site, parsed.SiteOrigin);
        Assert.Equal(2, parsed.Scopes.Count);
        Assert.Equal("empty=; sid=private-cookie", parsed.Scopes.Single(scope => scope.Origin == Site).Cookie);
        Assert.Equal(original.Serialize(), parsed.Serialize());
        Assert.DoesNotContain("private", parsed.ToString());
        Assert.DoesNotContain("private", parsed.Scopes[0].ToString());
        Assert.Null(BrowserSiteSession.FromSiteAuthSession(new("other", "private", "books.example")));
        Assert.Throws<InvalidOperationException>(() => BrowserSiteSession.FromSiteAuthSession(new("browser", original.Serialize(), "evil.example")));
    }

    [Fact]
    public void CacheIdentityIsOpaqueStableAndSeparatedByActualSession()
    {
        var first = Snapshot();
        var reordered = first with { Scopes = first.Scopes.Reverse().ToArray() };
        Assert.Equal(first.GetCacheKey(), reordered.GetCacheKey());
        Assert.Matches("^browser-[0-9a-f]{64}$", first.GetCacheKey());
        Assert.NotEqual(first.GetCacheKey(), (first with { Scopes = [new() { Origin = Site, Cookie = "sid=another-user" }] }).GetCacheKey());
    }

    [Fact]
    public void GetterCookieAccessorDoesNotExposeSessionOnSubdomainsOrDifferentPorts()
    {
        using var config = new BookGetterConfig(new Options { SiteSession = new("browser", Snapshot().Serialize(), "books.example") },
            new HttpClient(), new CookieContainer(), null, null);
        Assert.Equal("private-cookie", config.GetBrowserCookie(new(Site + "/page"), "sid"));
        Assert.Null(config.GetBrowserCookie(new(Api + "/page"), "sid"));
        Assert.Null(config.GetBrowserCookie(new("http://books.example/page"), "sid"));
        Assert.Null(config.GetBrowserCookie(new("https://books.example:444/page"), "sid"));
        Assert.Null(config.GetBrowserCookie(new("https://user@books.example/page"), "sid"));
        Assert.Empty(config.CookieContainer.GetAllCookies());
        config.SetBrowserHeader(new(Site + "/page"), "X-XSRF-Token", "new-token");
        config.SetBrowserHeader(new(Site), "X-XSRF-Token", null);
        Assert.Throws<InvalidOperationException>(() => config.SetBrowserHeader(new("https://cdn.books.example/"), "X-XSRF-Token", "private"));
        Assert.Throws<InvalidOperationException>(() => config.SetBrowserHeader(new(Site), "Host", "private"));
        Assert.Throws<InvalidOperationException>(() => config.SetBrowserHeader(new(Site), "X-XSRF-Token", "private\r\nOther: secret"));
    }

    [Theory]
    [InlineData("author.today", "api.author.today")]
    [InlineData("bookriver.ru", "api.bookriver.ru")]
    public void ConfirmedApiExchangeCannotCreateArbitraryOriginOrTransferCookies(string site, string api)
    {
        var snapshot = new BrowserSiteSession { SiteOrigin = "https://www." + site, Scopes = [new() { Origin = "https://www." + site, Cookie = "sid=private" }] };
        using var config = new BookGetterConfig(new Options { SiteSession = new("browser", snapshot.Serialize(), site) }, new HttpClient(), new CookieContainer(), null, null);
        config.SetBrowserApiHeader(new("https://" + site), new("https://" + api), "Authorization", "Bearer exchanged");
        Assert.Null(config.GetBrowserCookie(new("https://" + api), "sid"));
        Assert.Throws<InvalidOperationException>(() => config.SetBrowserApiHeader(new("https://other.example"), new("https://" + api), "Authorization", "Bearer private"));
        Assert.Throws<InvalidOperationException>(() => config.SetBrowserApiHeader(new("https://" + site), new("https://evil.example"), "Authorization", "Bearer private"));
        Assert.Throws<InvalidOperationException>(() => config.SetBrowserApiHeader(new("https://" + site), new("https://" + api), "Cookie", "sid=private"));
        Assert.Throws<InvalidOperationException>(() => config.SetBrowserApiHeader(new("https://" + site), new("http://" + api), "Authorization", "Bearer private"));
    }

    [Theory]
    [InlineData("http://books.example")]
    [InlineData("https://books.example:444")]
    [InlineData("https://user@books.example")]
    [InlineData("https://books.example/profile")]
    [InlineData("https://books.example/?token=private")]
    [InlineData("https://books.example/#private")]
    [InlineData("https://books.example\r\n")]
    [InlineData("https://books.example\\@evil.example")]
    public void NonOriginsAreRejectedWithoutEchoingSecrets(string origin)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            (Snapshot() with { SiteOrigin = origin, Scopes = [new() { Origin = origin, Cookie = "sid=private" }] }).Serialize());
        Assert.DoesNotContain("private", error.ToString());
    }

    [Theory]
    [InlineData("sid=a\r\nAuthorization: private")]
    [InlineData("bad name=value")]
    [InlineData("sid=a; sid=b")]
    [InlineData("sid=a; noequals")]
    [InlineData("$Path=/")]
    [InlineData("sid=one,two")]
    public void MalformedCookieHeaderIsRejected(string cookie) => Assert.Throws<InvalidOperationException>(() =>
        (Snapshot() with { Scopes = [new() { Origin = Site, Cookie = cookie }] }).Serialize());

    [Theory]
    [InlineData("Host", "evil.example")]
    [InlineData("Cookie", "sid=private")]
    [InlineData("Referer", "https://evil.example/")]
    [InlineData("Authorization", "Bearer a\r\nCookie: sid=private")]
    [InlineData("Authorization", "")]
    public void OnlyBoundedCredentialHeadersAreAccepted(string name, string value) => Assert.Throws<InvalidOperationException>(() =>
        (Snapshot() with { Scopes = [new() { Origin = Site, Headers = new Dictionary<string, string> { [name] = value } }] }).Serialize());

    [Fact]
    public void BoundsVersionDuplicateOriginsAndEmptyCaptureAreEnforced()
    {
        var snapshot = Snapshot();
        Assert.Throws<InvalidOperationException>(() => (snapshot with { Version = 2 }).Serialize());
        Assert.Throws<InvalidOperationException>(() => (snapshot with { UserAgent = new string('a', 1025) }).Serialize());
        Assert.Throws<InvalidOperationException>(() => (snapshot with { Scopes = [] }).Serialize());
        Assert.Throws<InvalidOperationException>(() => (snapshot with { Scopes = [new() { Origin = Site }] }).Serialize());
        Assert.Throws<InvalidOperationException>(() => (snapshot with { Scopes = [snapshot.Scopes[0], snapshot.Scopes[0]] }).Serialize());
        Assert.Throws<InvalidOperationException>(() => (snapshot with { Scopes = [new() { Origin = Site, Cookie = "sid=" + new string('a', 16384) }] }).Serialize());
        Assert.Throws<InvalidOperationException>(() => (snapshot with { Scopes = [new() { Origin = Site, Headers = new Dictionary<string, string> { ["Authorization"] = new string('a', 8193) } }] }).Serialize());
        Assert.Throws<InvalidOperationException>(() => BrowserSiteSession.Deserialize(new string('a', BrowserSiteSession.MaximumJsonBytes + 1)));
        Assert.Throws<InvalidOperationException>(() => BrowserSiteSession.Deserialize(snapshot.Serialize().Replace("\"version\":1", "\"version\":1,\"version\":1")));
        Assert.Throws<InvalidOperationException>(() => BrowserSiteSession.Deserialize(snapshot.Serialize().Replace("\"authorization\"", "\"unknown\"", StringComparison.OrdinalIgnoreCase)));
        Assert.Throws<InvalidOperationException>(() => BrowserSiteSession.Deserialize("{\"version\":\"private\"}"));
    }

    [Theory]
    [InlineData("https://books.example/page", "Cookie", true)]
    [InlineData("https://books.example/page", "X-CSRF-Token", true)]
    [InlineData("https://api.books.example/data", "Authorization", true)]
    [InlineData("https://api.books.example/data", "auth-token", true)]
    [InlineData("https://api.books.example/data", "Cookie", false)]
    [InlineData("https://images.books.example/cover.jpg", "Cookie", false)]
    [InlineData("https://books.example.evil.test/", "Cookie", false)]
    [InlineData("http://books.example/", "Cookie", false)]
    [InlineData("https://books.example:444/", "Cookie", false)]
    [InlineData("https://user@books.example/", "Cookie", false)]
    public async Task SnapshotIsAppliedToExactOriginOnly(string destination, string header, bool expected)
    {
        var snapshot = Snapshot();
        var options = new Options { SiteSession = new("browser", snapshot.Serialize(), "books.example") };
        using var client = new HttpClient(new BrowserSessionHandler(snapshot)
        {
            InnerHandler = new CredentialHeaderScopeHandler(options)
            {
                InnerHandler = new Handler(request =>
                {
                    Assert.Equal(expected, request.Headers.Contains(header));
                    Assert.DoesNotContain(request.Headers.SelectMany(pair => pair.Value), value => value.Contains("stale"));
                    return new(HttpStatusCode.OK);
                })
            }
        });
        client.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", "sid=stale");
        foreach (var name in BrowserSiteSession.AllowedHeaders) client.DefaultRequestHeaders.TryAddWithoutValidation(name, "stale");
        using var response = await client.GetAsync(destination);
    }

    [Fact]
    public async Task CookieRotationPathsDeletionAndForeignDomainNeverLeakToAnotherCapturedOrigin()
    {
        var call = 0;
        using var client = new HttpClient(new BrowserSessionHandler(Snapshot())
        {
            InnerHandler = new Handler(request =>
            {
                var cookie = string.Join("; ", request.Headers.TryGetValues("Cookie", out var values) ? values : []);
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                switch (++call)
                {
                    case 1:
                        Assert.Contains("sid=private-cookie", cookie);
                        response.Headers.TryAddWithoutValidation("Set-Cookie", new[]
                        { "sid=rotated; Path=/; Secure", "sid=narrow; Path=/private; Secure", "path=local; Path=/private; Secure", "foreign=bad; Domain=evil.example; Path=/", "broad=private; Domain=.books.example; Path=/", "empty=; Max-Age=0; Path=/" });
                        break;
                    case 2:
                        Assert.Contains("sid=rotated", cookie);
                        Assert.Contains("sid=narrow", cookie);
                        Assert.True(cookie.IndexOf("sid=narrow", StringComparison.Ordinal) < cookie.IndexOf("sid=rotated", StringComparison.Ordinal));
                        Assert.Contains("path=local", cookie);
                        Assert.DoesNotContain("empty=", cookie);
                        Assert.DoesNotContain("foreign=", cookie);
                        break;
                    case 3: Assert.DoesNotContain("path=", cookie); Assert.DoesNotContain("sid=narrow", cookie); break;
                    case 4: Assert.Empty(cookie); Assert.True(request.Headers.Contains("Authorization")); break;
                    case 5: Assert.Empty(cookie); Assert.False(request.Headers.Contains("Authorization")); break;
                }
                return response;
            })
        });
        foreach (var url in new[] { Site + "/", Site + "/private/one", Site + "/public", Api + "/data", "https://cdn.books.example/image" })
            using (await client.GetAsync(url)) { }
        Assert.Equal(5, call);
    }

    [Fact]
    public async Task LoaderCookiesStayOnPrimaryOriginAndSnapshotIsFrozen()
    {
        var loader = new CookieContainer();
        loader.Add(new Cookie("mature", "1", "/", ".books.example"));
        var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer initial" };
        var snapshot = Snapshot() with { Scopes = [new() { Origin = Site, Headers = headers }, new() { Origin = Api }] };
        var calls = 0;
        using var client = new HttpClient(new BrowserSessionHandler(snapshot, loader)
        {
            InnerHandler = new Handler(request =>
            {
                if (++calls == 1)
                {
                    Assert.Equal("Bearer initial", request.Headers.Authorization.ToString());
                    Assert.Contains("mature=1", request.Headers.GetValues("Cookie").Single());
                }
                else Assert.False(request.Headers.Contains("Cookie"));
                return new(HttpStatusCode.OK);
            })
        });
        headers["Authorization"] = "Bearer changed";
        using (await client.GetAsync(Site)) { }
        using (await client.GetAsync(Api)) { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnonymousMirrorAndForeignHostDoNotReceiveSnapshot(bool foreignHost)
    {
        using var client = new HttpClient(new BrowserSessionHandler(Snapshot(), allowCredentials: foreignHost)
        {
            InnerHandler = new Handler(request =>
            {
                Assert.False(request.Headers.Contains("Cookie"));
                Assert.All(BrowserSiteSession.AllowedHeaders, name => Assert.False(request.Headers.Contains(name)));
                return new(HttpStatusCode.OK);
            })
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, Site);
        if (foreignHost) request.Headers.Host = "evil.example";
        request.Headers.TryAddWithoutValidation("Cookie", "stale=private");
        using var response = await client.SendAsync(request);
    }

    [Theory]
    [InlineData("site-cookie", 1)]
    [InlineData("site-header", 1)]
    [InlineData("empty-mirror-scope", 1)]
    [InlineData("mirror-cookie", 0)]
    [InlineData("mirror-header", 0)]
    [InlineData("api-only", 0)]
    [InlineData("untrusted-mirror", 0)]
    [InlineData("no-mirror", 0)]
    [InlineData("no-session", 0)]
    [InlineData("typed-session", 0)]
    public void TrustedMirrorWarnsOnceOnlyWhenCanonicalBrowserCredentialsCannotBeApplied(string scenario, int warnings)
    {
        const string mirrorOrigin = "https://mirror.books.example";
        var snapshot = Snapshot();
        if (scenario == "site-header") snapshot = snapshot with
        {
            Scopes = [new() { Origin = Site, Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer private-site" } }]
        };
        if (scenario == "api-only") snapshot = snapshot with { Scopes = [new() { Origin = Site }, snapshot.Scopes[1]] };
        if (scenario is "empty-mirror-scope" or "mirror-cookie" or "mirror-header") snapshot = snapshot with
        {
            Scopes = [.. snapshot.Scopes, new()
            {
                Origin = mirrorOrigin,
                Cookie = scenario == "mirror-cookie" ? "sid=private-mirror" : null,
                Headers = scenario == "mirror-header" ? new Dictionary<string, string> { ["Authorization"] = "Bearer private-mirror" } : new Dictionary<string, string>()
            }]
        };
        var options = new Options
        {
            Timeout = 20,
            SiteSession = scenario switch
            {
                "no-session" => null,
                "typed-session" => new("libsocial", "private-api", "books.example"),
                _ => new(BrowserSiteSession.Kind, snapshot.Serialize(), "books.example")
            }
        };
        var logger = new WarningLogger();
        var route = scenario == "no-mirror" ? null : new SiteMirrorRoute(new(Site), new(Site), new(mirrorOrigin), scenario != "untrusted-mirror");
        using var config = BookGetterConfig.GetDefault(options, logger, route, siteRequestPolicy: new SiteRequestPolicy());
        config.CreateAdditionalClient();
        config.CreateAdditionalClient();
        Assert.Equal(warnings, logger.Messages.Count);
        foreach (var message in logger.Messages)
        {
            Assert.Contains("не действует на зеркале", message);
            Assert.Contains("отключите зеркало", message);
            Assert.DoesNotContain("private", message);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrustedMirrorNeverInheritsCanonicalCookieButKeepsItsOwnScopeAndSeparateApi(bool capturedMirror)
    {
        const string mirrorOrigin = "https://mirror.books.example";
        var snapshot = Snapshot();
        if (capturedMirror) snapshot = snapshot with
        {
            Scopes = [.. snapshot.Scopes, new() { Origin = mirrorOrigin, Cookie = "sid=own-mirror-cookie" }]
        };
        var options = new Options { SiteSession = new(BrowserSiteSession.Kind, snapshot.Serialize(), "books.example") };
        var calls = 0;
        using var client = new HttpClient(new MirrorRoutingHandler(new(new(Site), new(Site), new(mirrorOrigin), true))
        {
            InnerHandler = new BrowserSessionHandler(snapshot)
            {
                InnerHandler = new CredentialHeaderScopeHandler(options)
                {
                    InnerHandler = new Handler(request =>
                    {
                        calls++;
                        if (request.RequestUri == new Uri(mirrorOrigin + "/book"))
                        {
                            Assert.Equal(capturedMirror, request.Headers.Contains("Cookie"));
                            if (capturedMirror) Assert.Equal("sid=own-mirror-cookie", request.Headers.GetValues("Cookie").Single());
                            Assert.All(BrowserSiteSession.AllowedHeaders, name => Assert.False(request.Headers.Contains(name)));
                        }
                        else
                        {
                            Assert.Equal(new Uri(Api + "/data"), request.RequestUri);
                            Assert.False(request.Headers.Contains("Cookie"));
                            Assert.Equal("Bearer private-api", request.Headers.Authorization.ToString());
                        }
                        return new(HttpStatusCode.OK);
                    })
                }
            }
        });
        using (await client.GetAsync(Site + "/book")) { }
        using (await client.GetAsync(Api + "/data")) { }
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task MisconfiguredLegacyScopeWithoutBrowserInjectorFailsClosed()
    {
        using var client = new HttpClient(new CredentialHeaderScopeHandler(new Options { SiteSession = new("browser", Snapshot().Serialize(), "books.example") })
        {
            InnerHandler = new Handler(request =>
            {
                Assert.False(request.Headers.Contains("Authorization"));
                Assert.False(request.Headers.Contains("Cookie"));
                return new(HttpStatusCode.OK);
            })
        });
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer private");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", "sid=private");
        using var response = await client.GetAsync(Site);
    }

    [Fact]
    public async Task RedirectReceivesOnlyItsOwnSnapshotAndUpdatedCookieOnSameOrigin()
    {
        var count = 0;
        var policy = new RequestPolicyHandler(new RequestPacer(new Options { Delay = 0 }, new SiteRequestPolicy()), null,
            new BrowserSessionHandler(Snapshot())
            {
                InnerHandler = new Handler(request =>
                {
                    var response = new HttpResponseMessage(++count < 4 ? HttpStatusCode.Redirect : HttpStatusCode.OK);
                    switch (count)
                    {
                        case 1:
                            response.Headers.Location = new(Site + "/second");
                            response.Headers.TryAddWithoutValidation("Set-Cookie", "sid=rotated; Path=/");
                            break;
                        case 2:
                            Assert.Contains("sid=rotated", request.Headers.GetValues("Cookie").Single());
                            response.Headers.Location = new(Api + "/next");
                            break;
                        case 3:
                            Assert.False(request.Headers.Contains("Cookie"));
                            Assert.Equal("Bearer private-api", request.Headers.Authorization.ToString());
                            response.Headers.Location = new("https://evil.example/final");
                            break;
                        case 4:
                            Assert.False(request.Headers.Contains("Cookie"));
                            Assert.All(BrowserSiteSession.AllowedHeaders, name => Assert.False(request.Headers.Contains(name)));
                            break;
                    }
                    return response;
                })
            });
        using var client = new HttpClient(policy);
        using var response = await client.GetAsync(Site);
        Assert.Equal(4, count);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> action) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(action(request));
    }

    private sealed class WarningLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception error, Func<TState, Exception, string> format)
        {
            if (level == LogLevel.Warning) Messages.Add(format(state, error));
        }
    }
}
