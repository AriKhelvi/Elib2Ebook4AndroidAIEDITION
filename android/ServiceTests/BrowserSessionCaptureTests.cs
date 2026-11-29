using E2E.Droid.Services;
using Elib2Ebook.DomainServices.Configs;

namespace ServiceTests;

public sealed class BrowserSessionCaptureTests
{
    private static readonly Uri Site = new("https://reader.example/");
    private static readonly Uri Api = new("https://api.reader.example/account?code=never-store-query");

    [Fact]
    public void CaptureRequiresCompletedSelectedPageAndDoesNotReadCookiesBeforeConfirmation()
    {
        var capture = new BrowserSessionCapture(Site);
        var reads = 0;
        string Cookies(Uri _) { reads++; return "sid=secret"; }
        Assert.Throws<InvalidOperationException>(() => capture.Capture(Site, "UA", Cookies));
        capture.BeginNavigation(Site);
        capture.Observe(Api, Headers(("Authorization", "Bearer secret"), ("Origin", Site.GetLeftPart(UriPartial.Authority))));
        Assert.Throws<InvalidOperationException>(() => capture.Capture(Site, "UA", Cookies));
        Assert.Equal(0, reads);
        capture.CompleteNavigation(Site, true);
        var snapshot = capture.Capture(Site, "Actual native UA", Cookies);
        Assert.Equal(3, reads);
        Assert.Equal("Actual native UA", snapshot.UserAgent);
        Assert.Equal("https://reader.example", snapshot.SiteOrigin);
        Assert.DoesNotContain("never-store-query", snapshot.Serialize());
    }

    [Fact]
    public void CookiesAreReadAtOriginRootAndKeptSeparateIncludingHttpOnlyValuesFromNativeProvider()
    {
        var capture = Ready();
        var reads = new List<Uri>();
        var snapshot = capture.Capture(new("https://reader.example/private/book/4"), "UA", uri =>
        {
            reads.Add(uri);
            return uri.Host == "reader.example" ? "sid=primary-http-only" : "sid=www-other";
        });
        Assert.All(reads, uri => Assert.Equal("/", uri.AbsolutePath));
        Assert.Equal(new[] { "https://reader.example/", "https://www.reader.example/" }, reads.Select(uri => uri.AbsoluteUri));
        Assert.Equal("sid=primary-http-only", snapshot.Scopes.Single(scope => scope.Origin == "https://reader.example").Cookie);
        Assert.Equal("sid=www-other", snapshot.Scopes.Single(scope => scope.Origin == "https://www.reader.example").Cookie);
        Assert.All(snapshot.Scopes, scope => Assert.Empty(scope.Headers));
    }

    [Theory]
    [InlineData("Authorization")]
    [InlineData("AUTH-TOKEN")]
    [InlineData("access-token")]
    [InlineData("Session-Id")]
    [InlineData("X-Auth-Token")]
    [InlineData("X-CSRF-Token")]
    [InlineData("X-XSRF-Token")]
    [InlineData("Token")]
    public void CrossOriginAuthObservedFromSelectedSiteCreatesExactScope(string name)
    {
        var capture = Ready();
        capture.Observe(Api, Headers((name, "observed-secret"), ("Origin", "https://reader.example"),
            ("Password", "never-copy"), ("Cookie", "never-copy"), ("X-Other", "never-copy")));
        var snapshot = capture.Capture(Site, "UA", _ => null);
        var scope = Assert.Single(snapshot.Scopes, scope => scope.Headers.Count != 0);
        Assert.Equal("https://api.reader.example", scope.Origin);
        var header = Assert.Single(scope.Headers);
        Assert.Equal(name, header.Key, ignoreCase: true);
        Assert.Equal("observed-secret", header.Value);
        Assert.DoesNotContain("never-copy", snapshot.Serialize());
        Assert.DoesNotContain("observed-secret", capture.ToString());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("null", "https://reader.example/")]
    [InlineData("https://idp.example", "https://reader.example/")]
    [InlineData(null, "https://reader.example.evil.invalid/")]
    [InlineData(null, "http://reader.example/")]
    [InlineData(null, "https://reader.example:444/")]
    public void ThirdPartyRequestsWithoutSelectedPageInitiatorCannotExpandScope(string origin, string referer)
    {
        var capture = Ready();
        var headers = Headers(("Authorization", "Bearer idp-secret"));
        if (origin != null) headers.Add("Origin", origin);
        if (referer != null) headers.Add("Referer", referer);
        capture.Observe(new("https://idp.example/token"), headers);
        var reads = new List<string>();
        var snapshot = capture.Capture(Site, "UA", uri => { reads.Add(uri.Host); return "sid=primary"; });
        Assert.DoesNotContain("idp.example", reads);
        Assert.DoesNotContain(snapshot.Scopes, scope => scope.Origin.Contains("idp.example"));
    }

    [Fact]
    public void RefererCanConfirmCrossOriginRequestButResourceWithoutAuthDoesNotAddOrigin()
    {
        var capture = Ready();
        capture.Observe(Api, Headers(("Authorization", "Bearer API"), ("Referer", "https://www.reader.example/book/3")));
        capture.Observe(new("https://images.example/3.png"), Headers(("Referer", "https://reader.example/book/3")));
        var reads = new List<string>();
        var snapshot = capture.Capture(Site, null, uri => { reads.Add(uri.Host); return null; });
        Assert.Equal("https://api.reader.example", Assert.Single(snapshot.Scopes, scope => scope.Headers.Count != 0).Origin);
        Assert.DoesNotContain("images.example", reads);
    }

    [Fact]
    public void IdpNavigationDiscardsTokensAndIgnoresObservationsUntilSiteReturns()
    {
        var capture = Ready();
        capture.Observe(Site, Headers(("Authorization", "Bearer old-account")));
        capture.BeginNavigation(new("https://login.identity.example/"));
        capture.Observe(Api, Headers(("Authorization", "Bearer idp-account"), ("Origin", "https://reader.example")));
        capture.CompleteNavigation(new("https://login.identity.example/"), true);
        Assert.Throws<InvalidOperationException>(() => capture.Capture(Site, null, _ => "sid=unused"));
        capture.BeginNavigation(Site);
        capture.Observe(Site, Headers(("auth-token", "new-account")));
        capture.CompleteNavigation(Site, true);
        var snapshot = capture.Capture(Site, null, _ => null);
        Assert.Equal("new-account", Assert.Single(Assert.Single(snapshot.Scopes).Headers).Value);
        Assert.DoesNotContain("old-account", snapshot.Serialize());
        Assert.DoesNotContain("idp-account", snapshot.Serialize());
    }

    [Fact]
    public void CancelDropsCaptureBufferAndDoesNotReadOrDeleteBrowserCookies()
    {
        var capture = Ready();
        capture.Observe(Site, Headers(("Authorization", "Bearer secret")));
        capture.Stop();
        capture.BeginNavigation(Site);
        capture.CompleteNavigation(Site, true);
        capture.Observe(Site, Headers(("Authorization", "Bearer late")));
        Assert.Throws<InvalidOperationException>(() => capture.Capture(Site, null, _ => throw new Exception("Must not read cookies")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NavigationOrCancellationDuringNativeCookieReadPreventsCommit(bool cancel)
    {
        var capture = Ready();
        var reads = 0;
        Assert.Throws<InvalidOperationException>(() => capture.Capture(Site, null, _ =>
        {
            reads++;
            if (cancel) capture.Stop();
            else
            {
                capture.BeginNavigation(Site);
                capture.CompleteNavigation(Site, true);
            }
            return "sid=must-not-commit";
        }));
        Assert.Equal(1, reads);
    }

    [Fact]
    public void NativeCookieReadDoesNotHoldRequestObservationLock()
    {
        var capture = Ready();
        var snapshot = capture.Capture(Site, null, _ =>
        {
            var observe = Task.Run(() => capture.Observe(Site, Headers(("Authorization", "Bearer concurrent"))));
            Assert.True(observe.Wait(TimeSpan.FromSeconds(2)), "Перехват запроса не должен ждать CookieManager под общим lock.");
            return "sid=selected";
        });
        // Набор заголовков фиксируется перед чтением CookieManager, запоздалый запрос не меняет подтверждённый снимок.
        Assert.All(snapshot.Scopes, scope => Assert.Empty(scope.Headers));
    }

    [Fact]
    public void NavigationFailureAndOriginMismatchPreventConfirmation()
    {
        var capture = Ready();
        Assert.Throws<InvalidOperationException>(() => capture.Capture(new("https://www.reader.example/"), null, _ => "sid=secret"));
        capture.BeginNavigation(Site);
        capture.CompleteNavigation(Site, false);
        Assert.Throws<InvalidOperationException>(() => capture.Capture(Site, null, _ => "sid=secret"));
    }

    [Fact]
    public void OriginsAreBoundedAndPrimaryCookieScopesRetainPriority()
    {
        var capture = Ready();
        for (var i = 0; i < 30; i++)
            capture.Observe(new($"https://api{i}.example/"), Headers(("Authorization", $"Bearer value-{i}"), ("Origin", "https://reader.example")));
        var reads = new List<string>();
        var snapshot = capture.Capture(Site, null, uri => { reads.Add(uri.Host); return "sid=value"; });
        Assert.Equal(16, reads.Count);
        Assert.Equal(new[] { "reader.example", "www.reader.example" }, reads.Take(2));
        Assert.Equal(16, snapshot.Scopes.Count);
    }

    [Fact]
    public void InvalidAuthValuesDoNotCreateScopesAndNewTokenReplacesOldOne()
    {
        var capture = Ready();
        capture.Observe(Api, Headers(("Authorization", "Bearer wrong\r\nInjected: secret"), ("Origin", "https://reader.example")));
        capture.Observe(Api, Headers(("Authorization", new string('a', 8193)), ("Origin", "https://reader.example")));
        Assert.Throws<InvalidOperationException>(() => capture.Capture(Site, null, _ => null));
        capture.Observe(Site, Headers(("Authorization", "Bearer old")));
        capture.Observe(Site, Headers(("authorization", "Bearer new")));
        var snapshot = capture.Capture(Site, null, _ => null);
        Assert.Equal("Bearer new", Assert.Single(Assert.Single(snapshot.Scopes).Headers).Value);
    }

    [Theory]
    [InlineData("http://reader.example/")]
    [InlineData("https://reader.example:444/")]
    [InlineData("https://password@reader.example/")]
    [InlineData("https://reader.example.evil.invalid/")]
    public void UntrustedPageCannotBeConfirmed(string url)
    {
        var capture = Ready();
        Assert.False(capture.MatchesPage(new(url)));
        Assert.Throws<InvalidOperationException>(() => capture.Capture(new(url), null, _ => "sid=secret"));
    }

    [Fact]
    public void SuppliedAliasesCannotAuthorizeUnrelatedIdentityProvider()
    {
        var capture = new BrowserSessionCapture(Site, [new("https://idp.example/"), new("https://www.reader.example/")]);
        Assert.False(capture.MatchesPage(new("https://idp.example/")));
        Assert.True(capture.MatchesPage(new("https://www.reader.example/")));
    }

    [Fact]
    public void SnapshotIsIndependentFromLaterHeaderChangesAndConcurrentRequestsAreSafe()
    {
        var capture = Ready();
        Parallel.For(0, 50, i => capture.Observe(Api, Headers(("Authorization", $"Bearer value-{i}"), ("Origin", "https://reader.example"))));
        var snapshot = capture.Capture(Site, null, _ => null);
        var saved = snapshot.Serialize();
        capture.Observe(Api, Headers(("Authorization", "Bearer newer"), ("Origin", "https://reader.example")));
        Assert.Equal(saved, snapshot.Serialize());
        Assert.Equal("Bearer newer", Assert.Single(Assert.Single(capture.Capture(Site, null, _ => null).Scopes, scope => scope.Headers.Count != 0).Headers).Value);
    }

    private static BrowserSessionCapture Ready()
    {
        var capture = new BrowserSessionCapture(Site);
        capture.BeginNavigation(Site);
        capture.CompleteNavigation(Site, true);
        return capture;
    }

    private static Dictionary<string, string> Headers(params (string Name, string Value)[] headers)
        => headers.ToDictionary(header => header.Name, header => header.Value, StringComparer.OrdinalIgnoreCase);
}
