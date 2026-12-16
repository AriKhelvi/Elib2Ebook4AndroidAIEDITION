using System.Net;
using E2E.Droid.Services;
using Microsoft.Maui.Storage;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;

namespace ServiceTests;

public sealed class AccountAuthServiceTests
{
    [Fact]
    public async Task ExplicitMirrorDoesNotSwitchDownloadsOrUseTheOtherPort()
    {
        var fixture = new Fixture("{\"data\":{\"id\":42}}");
        const string site = "https://v2.slashlib.me/";
        var active = new SiteMirrorBinding("one", site, "https://reader.example/", true, true);
        var selected = new SiteMirrorBinding("two", site, "https://reader.example:8443/", false, true);
        fixture.Mirrors.ReplaceBindings([active, selected]);

        var account = await fixture.Service.SignInAsync("v2.slashlib.me", "Второе", selectedMirror: selected);

        Assert.Equal("https://reader.example:8443/ru/front/auth", fixture.Browser.Request.Origin.AbsoluteUri);
        Assert.False(fixture.Browser.Request.Matches(new(active.MirrorOrigin)));
        Assert.Equal(active.MirrorOrigin, fixture.Service.GetBrowserMirror("v2.slashlib.me").MirrorOrigin.AbsoluteUri);
        Assert.Equal(account.Id, (await fixture.Store.GetActiveAccountAsync("v2.slashlib.me")).Id);
        Assert.Empty(await fixture.Store.GetAccountsAsync("reader.example"));
    }

    [Theory]
    [InlineData("untrusted")]
    [InlineData("removed")]
    [InlineData("renamed")]
    [InlineData("moved")]
    [InlineData("wrong-site")]
    public async Task InvalidMirrorSelectionNeverFallsBackToAnotherSite(string change)
    {
        var fixture = new Fixture("{\"data\":{\"id\":42}}");
        var selected = new SiteMirrorBinding("selected", "https://mangalib.me/", "https://chosen.example/", false, change != "untrusted");
        var active = new SiteMirrorBinding("active", selected.CanonicalOrigin, "https://other.example/", true, true);
        fixture.Mirrors.ReplaceBindings(change switch
        {
            "removed" => [active],
            "renamed" => [active, selected with { MirrorOrigin = "https://new.example/" }],
            "moved" => [active, selected with { CanonicalOrigin = "https://ranobelib.me/" }],
            _ => [active, selected]
        });
        var host = change == "wrong-site" ? "ranobelib.me" : "mangalib.me";
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Service.SignInAsync(host, null, selectedMirror: selected));
        Assert.Null(fixture.Browser.Request);
        Assert.Equal(0, fixture.Handler.Calls);
        Assert.Empty(await fixture.Store.GetAccountsAsync(host));
    }

    [Fact]
    public async Task RevokingMirrorConsentWhileBrowserIsOpenStopsSignIn()
    {
        var fixture = new Fixture("{\"data\":{\"id\":42}}");
        var selected = new SiteMirrorBinding("chosen", "https://mangalib.me/", "https://chosen.example/", false, true);
        fixture.Mirrors.ReplaceBindings([selected]);
        fixture.Browser.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = fixture.Service.SignInAsync("mangalib.me", null, selectedMirror: selected);
        Assert.NotNull(fixture.Browser.Request);
        fixture.Mirrors.ReplaceBindings([selected with { TrustCredentials = false }]);
        fixture.Browser.Release.SetResult(true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
        Assert.Equal(0, fixture.Handler.Calls);
        Assert.Empty(await fixture.Store.GetAccountsAsync("mangalib.me"));
    }

    [Fact]
    public async Task ExplicitMirrorDoesNotRedirectProviderLoginToAThirdParty()
    {
        var fixture = new Fixture("{\"payload\":{\"data\":{\"id\":42}}}");
        var selected = new SiteMirrorBinding("chosen", "https://www.litres.ru/", "https://reader.example/", false, true);
        fixture.Mirrors.ReplaceBindings([selected]);
        var account = await fixture.Service.SignInAsync("litres.ru", null, selectedMirror: selected);
        Assert.Equal("https://www.litres.ru/", fixture.Browser.Request.Origin.AbsoluteUri);
        Assert.Null(fixture.Browser.Request.Mirror);
        Assert.Equal(account.Id, (await fixture.Store.GetActiveAccountAsync("litres.ru")).Id);
    }

    [Fact]
    public async Task LibSocialLoginUsesSelectedTrustedMirrorInsteadOfUnavailableCanonicalSite()
    {
        var fixture = new Fixture("{\"data\":{\"id\":42}}");
        fixture.Mirrors.ReplaceBindings([new("slash", "https://v2.slashlib.me/", "https://v2.shlib.life/", true, true)]);
        var account = await fixture.Service.SignInAsync("v2.slashlib.me", "Зеркало");

        Assert.Equal("https://v2.shlib.life/ru/front/auth", fixture.Browser.Request.Origin.AbsoluteUri);
        Assert.True(fixture.Browser.Request.Matches(new("https://v2.shlib.life/ru")));
        Assert.False(fixture.Browser.Request.Matches(new("https://v2.slashlib.me/ru")));
        Assert.Equal("https://hapi.hentaicdn.org/api/auth/me", fixture.Handler.Url);
        Assert.Equal("2", fixture.Handler.SiteId);
        Assert.Equal("42", account.Credential.Session.Subject);
        Assert.Equal(account.Id, (await fixture.Store.GetActiveAccountAsync("v2.slashlib.me")).Id);
        Assert.Empty(await fixture.Store.GetAccountsAsync("v2.shlib.life"));
        Assert.Null(fixture.Handler.Cookies);
    }

    [Theory]
    [InlineData("ranobelib.me", "api.cdnlibs.org", "3")]
    [InlineData("mangalib.me", "api.cdnlibs.org", "1")]
    [InlineData("mangalib.org", "api.cdnlibs.org", "1")]
    [InlineData("hentailib.me", "api.cdnlibs.org", "4")]
    [InlineData("v2.slashlib.me", "hapi.hentaicdn.org", "2")]
    public async Task LibSocialMirrorKeepsCanonicalApiAndAccountWhileRestrictingCaptureToChosenOrigin(string host, string apiHost, string siteId)
    {
        var fixture = new Fixture("{\"data\":{\"id\":42}}");
        fixture.Mirrors.ReplaceBindings([new("mirror", $"https://{host}/", "https://chosen-mirror.example:8443/", true, true)]);
        var account = await fixture.Service.SignInAsync(host, "Зеркало");

        var request = fixture.Browser.Request;
        Assert.Equal("https://chosen-mirror.example:8443/ru/front/auth", request.Origin.AbsoluteUri);
        Assert.True(request.Matches(new("https://chosen-mirror.example:8443/ru")));
        Assert.False(request.Matches(new("https://chosen-mirror.example/ru")));
        Assert.False(request.Matches(new($"https://{host}/ru")));
        Assert.Equal($"https://{apiHost}/api/auth/me", fixture.Handler.Url);
        Assert.Equal(siteId, fixture.Handler.SiteId);
        Assert.Equal($"https://{host}/", fixture.Handler.Referrer);
        Assert.Equal(account.Id, (await fixture.Store.GetActiveAccountAsync(host)).Id);
        Assert.Equal("libsocial", account.Credential.Session.Kind);
        Assert.Empty(await fixture.Store.GetAccountsAsync("chosen-mirror.example"));
    }

    [Fact]
    public async Task LibSocialUntrustedMirrorDoesNotOpenBrowserSendTokenOrChangeAccount()
    {
        var fixture = new Fixture("{\"data\":{\"id\":42}}");
        fixture.Mirrors.ReplaceBindings([new("slash", "https://v2.slashlib.me/", "https://v2.shlib.life/", true, false)]);
        var previous = await fixture.Store.SaveAccountAsync("v2.slashlib.me", new("previous", "private-password"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SignInAsync("v2.slashlib.me", null));

        Assert.Contains("Разрешить вход на зеркало", error.Message);
        Assert.Null(fixture.Browser.Request);
        Assert.Equal(0, fixture.Handler.Calls);
        Assert.Equal(previous.Id, (await fixture.Store.GetActiveAccountAsync("v2.slashlib.me")).Id);
        Assert.Single(await fixture.Store.GetAccountsAsync("v2.slashlib.me"));
    }

    [Fact]
    public async Task LibSocialInactiveMirrorDoesNotChangeCanonicalSignIn()
    {
        var fixture = new Fixture("{\"data\":{\"id\":42}}");
        fixture.Mirrors.ReplaceBindings([new("slash", "https://v2.slashlib.me/", "https://v2.shlib.life/", false, true)]);
        await fixture.Service.SignInAsync("v2.slashlib.me", null);
        Assert.Equal("https://v2.slashlib.me/ru/front/auth", fixture.Browser.Request.Origin.AbsoluteUri);
        Assert.Null(fixture.Browser.Request.Mirror);
    }

    [Fact]
    public async Task LibSocialMirrorProfileFailurePreservesPreviousAccount()
    {
        var fixture = new Fixture("{\"message\":\"private-failure\"}");
        fixture.Mirrors.ReplaceBindings([new("slash", "https://v2.slashlib.me/", "https://v2.shlib.life/", true, true)]);
        fixture.Handler.Status = HttpStatusCode.Unauthorized;
        var previous = await fixture.Store.SaveAccountAsync("v2.slashlib.me", new("previous", "private-password"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SignInAsync("v2.slashlib.me", null));

        Assert.Equal(previous.Id, (await fixture.Store.GetActiveAccountAsync("v2.slashlib.me")).Id);
        Assert.Single(await fixture.Store.GetAccountsAsync("v2.slashlib.me"));
        Assert.DoesNotContain("private", error.ToString());
        Assert.Equal("https://hapi.hentaicdn.org/api/auth/me", fixture.Handler.Url);
    }

    [Theory]
    [InlineData("success", true)]
    [InlineData("failure", true)]
    [InlineData("cancelled", true)]
    [InlineData("success", false)]
    [InlineData("failure", false)]
    [InlineData("cancelled", false)]
    public async Task BrowserSignInAutomaticallySavesEveryOutcomeOnlyWithOwnerMode(string outcome, bool enabled)
    {
        var directory = Path.Combine(Path.GetTempPath(), "e2e-auth-autosave-" + Guid.NewGuid().ToString("N"));
        try
        {
            var storage = new AutoSavedLogStorage();
            using var owner = new OwnerDiagnosticsService(storage, value => value == "synthetic-gate", directory,
                new RateLimitFixture.Platform());
            if (enabled) await owner.EnableAsync("synthetic-gate");
            var fixture = new Fixture("{\"data\":{\"id\":42}}", owner);
            fixture.Browser.Session = "synthetic-captured-token";
            fixture.Browser.Cancel = outcome == "cancelled";
            fixture.Handler.Status = outcome == "failure" ? HttpStatusCode.Forbidden : HttpStatusCode.OK;

            if (outcome == "success") Assert.NotNull(await fixture.Service.SignInAsync("mangalib.me", null));
            else if (outcome == "cancelled")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Service.SignInAsync("mangalib.me", null));
            else await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SignInAsync("mangalib.me", null));

            Assert.False(fixture.Service.IsBusy);
            Assert.Equal(enabled, owner.IsEnabled);
            Assert.Equal(enabled ? 1 : 0, storage.SaveCalls);
            if (enabled)
            {
                Assert.Null(owner.LastAutoSaveError);
                Assert.NotNull(owner.LastAutoSavedArchive);
                Assert.Contains("account-end", System.Text.Encoding.UTF8.GetString(storage.Text));
                using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(storage.Zip));
                Assert.Contains(archive.Entries, entry => entry.Name == "manifest.log");
            }
            else Assert.False(Directory.Exists(directory));
        }
        finally
        {
            Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), Path.GetFullPath(directory));
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task MyNovelsRequiresReturnFromRulateAndPreservesBothAccounts()
    {
        GetterResolver.Configure(["Elib2Ebook.ExternalServices.Rulate"]);
        SupportedSites.Configure([]);
        try
        {
            const string site = "mynovels.me";
            const string rulate = "tl.rulate.ru";
            var fixture = new Fixture("{}");
            var original = await fixture.Store.SaveAccountAsync(rulate, new("reader", "test-password"));
            Assert.True(AccountAuthService.Supports(site));
            Assert.Equal(site, GetterResolver.CredentialHost(new Uri("https://mynovels.me/book/9")));
            Assert.Equal(rulate, GetterResolver.CredentialHost(new Uri("https://tl.rulate.ru/book/9")));

            fixture.Browser.Session = BrowserSnapshot("https://tl.rulate.ru");
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SignInAsync(site, null));
            Assert.Empty(await fixture.Store.GetAccountsAsync(site));
            Assert.False(fixture.Browser.Request.Matches(new Uri("https://tl.rulate.ru/")));

            fixture.Browser.Session = BrowserSnapshot("https://mynovels.me");
            var added = await fixture.Service.SignInAsync(site, null);
            Assert.Equal("https://mynovels.me/", fixture.Browser.Request.Origin.AbsoluteUri);
            Assert.Equal(added.Id, (await fixture.Store.GetActiveAccountAsync(site)).Id);
            Assert.Equal(original.Id, (await fixture.Store.GetActiveAccountAsync(rulate)).Id);
        }
        finally
        {
            GetterResolver.Configure([]);
            SupportedSites.Configure([]);
        }
    }

    [Fact]
    public async Task CatalogSiteWithoutProfileAdapterSavesSeparateProtectedBrowserSession()
    {
        SupportedSites.Configure([]);
        Assert.True(AccountAuthService.Supports("browser-fixture.example"));
        var fixture = new Fixture("{}");
        fixture.Browser.Session = BrowserSnapshot("https://browser-fixture.example");
        var previous = await fixture.Store.SaveAccountAsync("browser-fixture.example", new("reader", "password"));
        var first = await fixture.Service.SignInAsync("browser-fixture.example", "Браузер");
        var second = await fixture.Service.SignInAsync("browser-fixture.example", null);
        Assert.Equal(BrowserSessionSource.Universal, fixture.Browser.Request.Source);
        Assert.Equal("https://browser-fixture.example/", fixture.Browser.Request.Origin.AbsoluteUri);
        Assert.Equal(BrowserSiteSession.Kind, first.Credential.Session.Kind);
        Assert.Null(first.Credential.Session.Subject);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("password", (await fixture.Store.GetAccountAsync("browser-fixture.example", previous.Id)).Credential.Password);
        Assert.Equal(0, fixture.Handler.Calls);
        Assert.DoesNotContain("private", string.Join("\n", fixture.Preferences.Values.Values));
        Assert.DoesNotContain("private", first.ToString());
    }

    [Theory]
    [InlineData("https://different.example")]
    [InlineData(null)]
    public async Task InvalidOrOtherSiteSnapshotIsNotSaved(string origin)
    {
        SupportedSites.Configure([]);
        var fixture = new Fixture("{}");
        fixture.Browser.Session = origin == null ? "private-invalid-json" : BrowserSnapshot(origin);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SignInAsync("browser-fixture.example", null));
        Assert.Empty(await fixture.Store.GetAccountsAsync("browser-fixture.example"));
        Assert.DoesNotContain("private", error.ToString());
        Assert.False(fixture.Service.IsBusy);
    }

    [Fact]
    public async Task CancelledGenericCapturePreservesSelectedAccountAndCannotReplaceUnknownIdentity()
    {
        SupportedSites.Configure([]);
        var fixture = new Fixture("{}");
        var previous = await fixture.Store.SaveAccountAsync("browser-fixture.example", new("reader", "password"));
        fixture.Browser.Cancel = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Service.SignInAsync("browser-fixture.example", null));
        Assert.Equal(previous.Id, (await fixture.Store.GetActiveAccountAsync("browser-fixture.example")).Id);
        fixture.Browser.Cancel = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SignInAsync("browser-fixture.example", null, accountId: previous.Id));
        Assert.Single(await fixture.Store.GetAccountsAsync("browser-fixture.example"));
    }

    [Theory]
    [InlineData("ifreedom.su", "/auth/")]
    [InlineData("boovell.ru", "/login/")]
    public async Task WordPressCaptureOpensLoginAndSavesOnlyServerConfirmedSession(string host, string loginPath)
    {
        SupportedSites.Configure([]);
        var fixture = new Fixture("<html><body class='site logged-in'><p>Reader</p></body></html>");
        var previous = await fixture.Store.SaveAccountAsync(host, new("old-reader", "private-password"));
        fixture.Browser.Session = BrowserSnapshot($"https://{host}", "wordpress_logged_in_fixture=private-cookie");

        var added = await fixture.Service.SignInAsync(host, "Браузер");

        Assert.Equal($"https://{host}{loginPath}", fixture.Browser.Request.Origin.AbsoluteUri);
        Assert.Equal(BrowserSessionSource.Universal, fixture.Browser.Request.Source);
        Assert.Equal($"https://{host}/", fixture.Handler.Url);
        Assert.Equal("wordpress_logged_in_fixture=private-cookie", fixture.Handler.Cookies);
        Assert.True(fixture.Handler.NoCache);
        Assert.Equal(HttpMethod.Get, fixture.Handler.Method);
        Assert.Equal(1, fixture.Handler.Calls);
        Assert.Equal(BrowserSiteSession.Kind, added.Credential.Session.Kind);
        Assert.Null(added.Credential.Session.Subject);
        Assert.Equal("private-password", (await fixture.Store.GetAccountAsync(host, previous.Id)).Credential.Password);
        Assert.Equal(added.Id, (await fixture.Store.GetActiveAccountAsync(host)).Id);
        Assert.DoesNotContain("private", string.Join("\n", fixture.Preferences.Values.Values));
        Assert.False(fixture.Service.IsBusy);
    }

    [Theory]
    [InlineData("ifreedom.su", "<body><p>Guest private-response</p></body>", "wordpress_logged_in_fixture=private-cookie", 200)]
    [InlineData("boovell.ru", "<body><p>Guest private-response</p></body>", "wordpress_logged_in_fixture=private-cookie", 200)]
    [InlineData("ifreedom.su", "<body class='logged-in'><form id='loginform'>private-response</form></body>", "wordpress_logged_in_fixture=private-cookie", 200)]
    [InlineData("boovell.ru", "<body class='logged-in'><div id='login_error'>private-response</div></body>", "wordpress_logged_in_fixture=private-cookie", 200)]
    [InlineData("ifreedom.su", "<body class='logged-in'></body>", "wordpress_test_cookie=private-cookie", 200)]
    [InlineData("boovell.ru", "<body class='logged-in'></body>", "wordpress_test_cookie=private-cookie", 200)]
    [InlineData("ifreedom.su", "<body>private-response</body>", "wordpress_logged_in_fixture=private-cookie", 403)]
    [InlineData("boovell.ru", "<body>private-response</body>", "wordpress_logged_in_fixture=private-cookie", 302)]
    public async Task WordPressGuestExpiredOrRejectedCapturePreservesPreviousAccount(string host, string response, string cookie, int status)
    {
        SupportedSites.Configure([]);
        var fixture = new Fixture(response);
        fixture.Handler.Status = (HttpStatusCode)status;
        var previous = await fixture.Store.SaveAccountAsync(host, new("old-reader", "private-password"));
        fixture.Browser.Session = BrowserSnapshot($"https://{host}", cookie);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SignInAsync(host, null));

        Assert.Single(await fixture.Store.GetAccountsAsync(host));
        Assert.Equal(previous.Id, (await fixture.Store.GetActiveAccountAsync(host)).Id);
        Assert.DoesNotContain("private", error.ToString());
        Assert.False(fixture.Service.IsBusy);
    }

    [Theory]
    [InlineData("ifreedom.su")]
    [InlineData("boovell.ru")]
    public async Task WordPressCapturePersistsCookieRenewedDuringServerConfirmation(string host)
    {
        SupportedSites.Configure([]);
        var fixture = new Fixture("<body class='logged-in'></body>");
        fixture.Browser.Session = BrowserSnapshot($"https://{host}", "wordpress_logged_in_fixture=private-old-cookie");
        fixture.Handler.SetCookie = "wordpress_logged_in_fixture=private-renewed-cookie; Path=/; Secure; HttpOnly";
        var account = await fixture.Service.SignInAsync(host, null);
        var stored = BrowserSiteSession.Deserialize(account.Credential.Session.AccessToken);
        Assert.Equal("wordpress_logged_in_fixture=private-renewed-cookie", Assert.Single(stored.Scopes).Cookie);
        Assert.DoesNotContain("private-old-cookie", account.Credential.Session.AccessToken);
        Assert.DoesNotContain("private", string.Join("\n", fixture.Preferences.Values.Values));
    }

    [Theory]
    [InlineData("ifreedom.su")]
    [InlineData("boovell.ru")]
    public async Task WordPressCaptureFromDifferentSiteIsNeverSentOrSaved(string host)
    {
        SupportedSites.Configure([]);
        var fixture = new Fixture("<body class='logged-in'></body>");
        fixture.Browser.Session = BrowserSnapshot("https://different.example", "wordpress_logged_in_fixture=private-cookie");
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SignInAsync(host, null));
        Assert.Equal(0, fixture.Handler.Calls);
        Assert.Empty(await fixture.Store.GetAccountsAsync(host));
    }

    private static string BrowserSnapshot(string origin, string cookie = "session=private-cookie") => new BrowserSiteSession
    {
        SiteOrigin = origin,
        Scopes = [new() { Origin = origin, Cookie = cookie }]
    }.Serialize();

    [Fact]
    public async Task BrowserSidIsSavedOnlyAfterAuthenticatedProfileAndDoesNotOverwriteOtherAccount()
    {
        var fixture = new Fixture("{\"payload\":{\"data\":{\"id\":42,\"login\":\"reader\"}}}");
        var first = await fixture.Store.SaveAccountAsync("litres.ru", new("old-reader", "password"), "Первый");
        var added = await fixture.Service.SignInAsync("litres.ru", "Второй");
        Assert.Equal("litres", added.Credential.Session.Kind);
        Assert.Equal("private-browser-session", added.Credential.Session.AccessToken);
        Assert.Equal(BrowserSessionSource.LitresSid, fixture.Browser.Request.Source);
        Assert.Equal("https://www.litres.ru/", fixture.Browser.Request.Origin.AbsoluteUri);
        Assert.Equal("https://api.litres.ru/foundation/api/users/me/detailed", fixture.Handler.Url);
        Assert.Equal("private-browser-session", fixture.Handler.Sid);
        Assert.Equal("password", (await fixture.Store.GetAccountAsync("litres.ru", first.Id)).Credential.Password);
        Assert.Equal(2, (await fixture.Store.GetAccountsAsync("litres.ru")).Count);
        Assert.DoesNotContain("private", fixture.Preferences.Values["cred-hosts"]);
    }

    [Theory]
    [InlineData("{\"payload\":{\"data\":{\"id\":0}}}")]
    [InlineData("{\"payload\":{\"data\":{\"title\":\"Book card\"}}}")]
    [InlineData("{\"error\":\"private-server-error\",\"payload\":{\"data\":{\"id\":42}}}")]
    [InlineData("{\"errors\":\"private-server-error\",\"payload\":{\"data\":{\"id\":42}}}")]
    [InlineData("<html>private-server-error</html>")]
    public async Task GuestCardOrMalformedResponseNeverCreatesAccountOrLeaksResponse(string response)
    {
        var fixture = new Fixture(response);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SignInAsync("litres.ru", null));
        Assert.Empty(await fixture.Store.GetAccountsAsync("litres.ru"));
        Assert.DoesNotContain("private", error.ToString());
        Assert.False(fixture.Service.IsBusy);
    }

    [Fact]
    public async Task YandexCookiesAreConfirmedByAuthenticatedProfileBeforePersistence()
    {
        var fixture = new Fixture("{\"data\":{\"userMeta\":{\"authenticated\":true},\"userProfile\":{\"id\":\"reader-id\",\"name\":\"Reader\",\"login\":\"reader\"}}}");
        fixture.Browser.Session = "Session_id=private-cookie; yandex_login=reader";
        var account = await fixture.Service.SignInAsync("books.yandex.ru", null);
        Assert.Equal("yandex-cookie", account.Credential.Session.Kind);
        Assert.Equal(fixture.Browser.Session, account.Credential.Session.AccessToken);
        Assert.Equal(BrowserSessionSource.YandexCookies, fixture.Browser.Request.Source);
        Assert.Equal("https://books.yandex.ru/node-api/bff-graphql-api/", fixture.Handler.Url);
        Assert.Equal(fixture.Browser.Session, fixture.Handler.Cookies);
    }

    [Fact]
    public async Task CancellingBrowserDoesNotChangePreviouslySelectedAccount()
    {
        var fixture = new Fixture("{}");
        var existing = await fixture.Store.SaveAccountAsync("litres.ru", new("old", "password"));
        fixture.Browser.Cancel = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Service.SignInAsync("litres.ru", null));
        Assert.Equal(existing.Id, (await fixture.Store.GetActiveAccountAsync("litres.ru")).Id);
        Assert.Null(fixture.Handler.Url);
    }

    [Theory]
    [InlineData("42", true)]
    [InlineData("84", false)]
    [InlineData(null, false)]
    public async Task RepeatedLoginMustMatchPreviouslyVerifiedIdentity(string oldSubject, bool accepted)
    {
        var fixture = new Fixture("{\"payload\":{\"data\":{\"id\":42,\"login\":\"reader\"}}}");
        var old = await fixture.Store.SaveAccountAsync("litres.ru", new(null, null, new("litres", "old-token", Subject: oldSubject)), "Мой аккаунт");
        if (accepted)
        {
            var updated = await fixture.Service.SignInAsync("litres.ru", old.Name, accountId: old.Id);
            Assert.Equal(old.Id, updated.Id);
            Assert.Equal("42", updated.Credential.Session.Subject);
            Assert.Equal("private-browser-session", updated.Credential.Session.AccessToken);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SignInAsync("litres.ru", old.Name, accountId: old.Id));
            Assert.Equal("old-token", (await fixture.Store.GetAccountAsync("litres.ru", old.Id)).Credential.Session.AccessToken);
        }
        Assert.Single(await fixture.Store.GetAccountsAsync("litres.ru"));
    }

    [Fact]
    public async Task BoostyAuthCookieIsValidatedWithPrivateProfileBeforeSaving()
    {
        var fixture = new Fixture("{\"id\":42,\"name\":\"Reader\"}");
        fixture.Browser.Session = Uri.EscapeDataString("{\"accessToken\":\"private-boosty-token\",\"refreshToken\":\"private-refresh\"}");
        var account = await fixture.Service.SignInAsync("boosty.to", null);
        Assert.Equal("boosty-cookie", account.Credential.Session.Kind);
        Assert.Equal("42", account.Credential.Session.Subject);
        Assert.Equal(BrowserSessionSource.BoostyAuthCookie, fixture.Browser.Request.Source);
        Assert.Equal("https://api.boosty.to/v1/user/current", fixture.Handler.Url);
        Assert.Null(fixture.Handler.Cookies);
    }

    [Theory]
    [InlineData("https://www.litres.ru/account", true)]
    [InlineData("https://www.litres.ru:443/account", true)]
    [InlineData("http://www.litres.ru/account", false)]
    [InlineData("https://www.litres.ru:444/account", false)]
    [InlineData("https://www.litres.ru.evil.example/account", false)]
    [InlineData("https://reader@www.litres.ru/account", false)]
    public void CapturedSessionBelongsToExactHttpsOrigin(string url, bool expected)
        => Assert.Equal(expected, new BrowserSessionRequest("Литрес", new("https://www.litres.ru/"),
            BrowserSessionSource.LitresSid).Matches(new(url)));

    [Fact]
    public async Task StrokiCapturedTokenRequiresPrivateProfileAndAlwaysGetsSeparateLocalAccount()
    {
        var fixture = new Fixture("{\"data\":{\"avatar\":null},\"error\":null}");
        var old = await fixture.Store.SaveAccountAsync("stroki.mts.ru", new("old-token", null), "Первый");
        var added = await fixture.Service.SignInAsync("stroki.mts.ru", "Второй");
        Assert.Equal("stroki-token", added.Credential.Session.Kind);
        Assert.Equal("private-browser-session", added.Credential.Session.AccessToken);
        Assert.Null(added.Credential.Session.Subject);
        Assert.Equal(BrowserSessionSource.StrokiToken, fixture.Browser.Request.Source);
        Assert.Equal("https://stroki.mts.ru/", fixture.Browser.Request.Origin.AbsoluteUri);
        Assert.Equal("https://stroki.mts.ru/api/clients/profiles", fixture.Handler.Url);
        Assert.Equal("private-browser-session", fixture.Handler.StrokiToken);
        Assert.Null(fixture.Handler.Cookies);
        Assert.NotEqual(old.Id, added.Id);
        Assert.Equal("old-token", (await fixture.Store.GetAccountAsync("stroki.mts.ru", old.Id)).Credential.Login);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SignInAsync("stroki.mts.ru", "Второй", accountId: added.Id));
        Assert.Equal(2, (await fixture.Store.GetAccountsAsync("stroki.mts.ru")).Count);
    }

    [Theory]
    [InlineData(400, "{\"error\":\"private Incorrect HEADERS\"}")]
    [InlineData(403, "{\"error\":\"private invalid token\"}")]
    [InlineData(200, "{\"data\":{\"title\":\"Public card\"}}")]
    public async Task StrokiDoesNotPersistUnconfirmedSession(int status, string response)
    {
        var fixture = new Fixture(response);
        fixture.Handler.Status = (HttpStatusCode)status;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SignInAsync("stroki.mts.ru", null));
        Assert.Empty(await fixture.Store.GetAccountsAsync("stroki.mts.ru"));
        Assert.DoesNotContain("private", error.ToString());
    }

    [Theory]
    [InlineData("litres.ru", 1)]
    [InlineData("books.yandex.ru", 1)]
    [InlineData("boosty.to", 1)]
    [InlineData("stroki.mts.ru", 1)]
    [InlineData("ranobelib.me", 1)]
    [InlineData("ifreedom.su", 1)]
    [InlineData("boovell.ru", 1)]
    public async Task BodyTimeoutAfterHeadersDoesNotSaveAccountAndReleasesBusyState(string host, int stalledRequest)
    {
        var fixture = new Fixture("{}");
        fixture.ClientTimeout = TimeSpan.FromMilliseconds(200);
        fixture.Browser.Session = SessionFor(host);
        var stalled = new StalledContent();
        fixture.Handler.ContentFactory = call => call == stalledRequest ? stalled : new StringContent("{\"access_token\":\"private-token\"}");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var signIn = fixture.Service.SignInAsync(host, null, cancellation.Token);
        await stalled.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => signIn.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Contains("не ответил вовремя", error.Message);
        Assert.DoesNotContain("private", error.ToString());
        Assert.Empty(await fixture.Store.GetAccountsAsync(host));
        Assert.False(fixture.Service.IsBusy);
        Assert.Equal(stalledRequest, fixture.Handler.Calls);
    }

    [Fact]
    public async Task UserCancellationDuringBodyReadRemainsCancellationAndPreservesOldAccount()
    {
        var fixture = new Fixture("{}");
        var previous = await fixture.Store.SaveAccountAsync("stroki.mts.ru", new("old", null), "Прежний");
        var stalled = new StalledContent();
        fixture.Handler.ContentFactory = _ => stalled;
        using var cancellation = new CancellationTokenSource();
        var signIn = fixture.Service.SignInAsync("stroki.mts.ru", null, cancellation.Token);
        await stalled.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => signIn.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(previous.Id, (await fixture.Store.GetActiveAccountAsync("stroki.mts.ru")).Id);
        Assert.Single(await fixture.Store.GetAccountsAsync("stroki.mts.ru"));
        Assert.False(fixture.Service.IsBusy);
    }

    [Theory]
    [InlineData("stroki.mts.ru", "{\"data\":{\"avatar\":null}}")]
    [InlineData("ranobelib.me", "{\"data\":{\"id\":42}}")]
    public async Task TimeSpentInBrowserDoesNotConsumeValidationBudget(string host, string response)
    {
        var fixture = new Fixture(response);
        fixture.ClientTimeout = TimeSpan.FromMilliseconds(200);
        fixture.Browser.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var signIn = fixture.Service.SignInAsync(host, null, cancellation.Token);
        await Task.Delay(400, cancellation.Token);
        Assert.False(signIn.IsCompleted);
        Assert.Equal(0, fixture.Handler.Calls);
        fixture.Browser.Release.SetResult(true);
        var account = await signIn.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotNull(account);
        Assert.False(fixture.Service.IsBusy);
    }

    [Theory]
    [InlineData("ranobelib.me", "3", "api.cdnlibs.org")]
    [InlineData("mangalib.me", "1", "api.cdnlibs.org")]
    [InlineData("mangalib.org", "1", "api.cdnlibs.org")]
    [InlineData("hentailib.me", "4", "api.cdnlibs.org")]
    [InlineData("v2.slashlib.me", "2", "hapi.hentaicdn.org")]
    public async Task LibSocialStartsOnSelectedSiteAndValidatesCapturedTokenBeforeSaving(string host, string siteId, string apiHost)
    {
        var fixture = new Fixture("{\"data\":{\"id\":42}}");
        var previous = await fixture.Store.SaveAccountAsync(host, new("previous", "previous-password"));
        var account = await fixture.Service.SignInAsync(host, "Браузер");

        Assert.Equal(BrowserSessionSource.LibSocialToken, fixture.Browser.Request.Source);
        Assert.Equal($"https://{host}/ru/front/auth", fixture.Browser.Request.Origin.AbsoluteUri);
        Assert.Equal(0, fixture.Browser.Authorizations);
        Assert.Equal(1, fixture.Handler.Calls);
        Assert.Equal($"https://{apiHost}/api/auth/me", fixture.Handler.Url);
        Assert.Equal("Bearer " + fixture.Browser.Session, fixture.Handler.Authorization);
        Assert.Equal(siteId, fixture.Handler.SiteId);
        Assert.Equal($"https://{host}/", fixture.Handler.Referrer);
        Assert.Equal("application/json", fixture.Handler.Accept);
        Assert.Equal("libsocial", account.Credential.Session.Kind);
        Assert.Equal("42", account.Credential.Session.Subject);
        Assert.Equal(fixture.Browser.Session, account.Credential.Session.AccessToken);
        Assert.Equal("previous-password", (await fixture.Store.GetAccountAsync(host, previous.Id)).Credential.Password);
        Assert.DoesNotContain(fixture.Browser.Session, fixture.Preferences.Values["cred-hosts"]);
    }

    [Theory]
    [InlineData("{\"data\":{\"id\":0}}", 200)]
    [InlineData("{\"data\":{\"name\":\"Guest\"}}", 200)]
    [InlineData("private-response", 200)]
    [InlineData("{\"data\":{\"id\":42}}", 401)]
    [InlineData("<html>private-protection-page</html>", 403)]
    [InlineData("<html>private-protection-page</html>", 200)]
    [InlineData("{\"data\":{\"id\":42}}", 302)]
    [InlineData("{\"error\":\"private-server-error\",\"data\":{\"id\":42}}", 200)]
    public async Task LibSocialUnconfirmedProfileDoesNotReplaceAnExistingAccount(string response, int status)
    {
        var fixture = new Fixture(response);
        fixture.Handler.Status = (HttpStatusCode)status;
        var previous = await fixture.Store.SaveAccountAsync("ranobelib.me", new("previous", "previous-password"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SignInAsync("ranobelib.me", null));
        Assert.Equal(previous.Id, (await fixture.Store.GetActiveAccountAsync("ranobelib.me")).Id);
        Assert.Single(await fixture.Store.GetAccountsAsync("ranobelib.me"));
        Assert.DoesNotContain("private", error.ToString());
        Assert.False(fixture.Service.IsBusy);
    }

    [Theory]
    [InlineData("https://api.cdnlibs.org/api")]
    [InlineData("https://different.example/api/auth/me")]
    public async Task LibSocialRedirectedProfileDoesNotSaveOrReplaceAccount(string finalUrl)
    {
        var fixture = new Fixture("{\"data\":{\"id\":42}}");
        fixture.Handler.FinalUrl = finalUrl;
        var previous = await fixture.Store.SaveAccountAsync("mangalib.me", new("previous", "previous-password"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SignInAsync("mangalib.me", null));

        Assert.Equal(previous.Id, (await fixture.Store.GetActiveAccountAsync("mangalib.me")).Id);
        Assert.Single(await fixture.Store.GetAccountsAsync("mangalib.me"));
        Assert.DoesNotContain("private", error.ToString());
        Assert.False(fixture.Service.IsBusy);
    }

    [Fact]
    public async Task LibSocialCancellationAndMissingTokenNeverReachProfileOrSave()
    {
        var fixture = new Fixture("{\"data\":{\"id\":42}}");
        fixture.Browser.Cancel = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Service.SignInAsync("ranobelib.me", null));
        fixture.Browser.Cancel = false;
        fixture.Browser.Session = null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SignInAsync("ranobelib.me", null));
        Assert.Empty(await fixture.Store.GetAccountsAsync("ranobelib.me"));
        Assert.Equal(0, fixture.Handler.Calls);
        Assert.False(fixture.Service.IsBusy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateLibSocialCaptureKeepsFailedSessionOnlyInExplicitOwnerTrace(bool transportFailure)
    {
        var directory = Path.Combine(Path.GetTempPath(), "e2e-auth-private-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var owner = new OwnerDiagnosticsService(new UnusedLogStorage(), value => value == "synthetic-gate", directory);
            await owner.EnableAsync("synthetic-gate");
            var captureDirectory = owner.Capture.DirectoryPath;
            var fixture = new Fixture("<html>synthetic-private-server-body</html>", owner);
            fixture.Browser.Session = "synthetic-captured-libsocial-token";
            fixture.Handler.Status = HttpStatusCode.Forbidden;
            if (transportFailure) fixture.Handler.Failure = new HttpRequestException("synthetic-private-network-detail");
            var previous = await fixture.Store.SaveAccountAsync("mangalib.me", new("previous", "previous-password"));

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SignInAsync("mangalib.me", null));
            // Экран показывает только безопасную ошибку сервисного слоя.
            fixture.Toasts.Show(error.Message, ToastKind.Error);
            owner.Disable();

            var privateText = ReadPrivateText(captureDirectory);
            Assert.Contains(fixture.Browser.Session, privateText);
            Assert.Contains("account-capture mangalib.me", privateText);
            Assert.Contains("account-error mangalib.me", privateText);
            Assert.Contains(transportFailure ? "synthetic-private-network-detail" : "HTTP 403", privateText);
            Assert.Equal(previous.Id, (await fixture.Store.GetActiveAccountAsync("mangalib.me")).Id);
            Assert.Single(await fixture.Store.GetAccountsAsync("mangalib.me"));
            Assert.False(fixture.Service.IsBusy);
            Assert.DoesNotContain("synthetic-", error.ToString());
            Assert.DoesNotContain("synthetic-", string.Join("\n", fixture.Toasts.Toasts.Select(toast => toast.Text)));
            Assert.DoesNotContain("synthetic-", string.Join("\n", fixture.Preferences.Values.Values));
            Assert.DoesNotContain(fixture.Browser.Session, string.Join("\n", fixture.Storage.Values.Values));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task LibSocialFailureWithOwnerModeOffCreatesNoPrivateCapture()
    {
        var directory = Path.Combine(Path.GetTempPath(), "e2e-auth-private-off-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var owner = new OwnerDiagnosticsService(new UnusedLogStorage(), _ => true, directory);
            var fixture = new Fixture("<html>synthetic-private-response</html>", owner);
            fixture.Browser.Session = "synthetic-captured-libsocial-token";
            fixture.Handler.Status = HttpStatusCode.Forbidden;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SignInAsync("mangalib.me", null));
            Assert.False(owner.IsEnabled);
            Assert.False(owner.HasCapture);
            Assert.False(Directory.Exists(directory));
            Assert.DoesNotContain("synthetic-", error.ToString());
            Assert.Empty(await fixture.Store.GetAccountsAsync("mangalib.me"));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LibSocialOwnerCaptureIsFixedAtOperationStartAndDisableRevokesOldReference(bool enabledAtStart)
    {
        var directory = Path.Combine(Path.GetTempPath(), "e2e-auth-private-race-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var owner = new OwnerDiagnosticsService(new UnusedLogStorage(), _ => true, directory);
            if (enabledAtStart) await owner.EnableAsync("synthetic-gate");
            var fixture = new Fixture("{\"data\":{\"id\":42}}", owner);
            fixture.Browser.Session = "synthetic-delayed-captured-token";
            fixture.Browser.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var operation = fixture.Service.SignInAsync("mangalib.me", null);
            Assert.False(operation.IsCompleted);
            var captureDirectory = owner.Capture?.DirectoryPath;
            if (enabledAtStart) owner.Disable();
            else
            {
                await owner.EnableAsync("synthetic-gate");
                captureDirectory = owner.Capture.DirectoryPath;
            }
            fixture.Browser.Release.SetResult(true);
            Assert.NotNull(await operation);
            owner.Disable();

            Assert.DoesNotContain(fixture.Browser.Session, ReadPrivateText(captureDirectory));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    private static string ReadPrivateText(string directory) => string.Join("\n",
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Select(File.ReadAllText));

    private static string SessionFor(string host) => host switch
    {
        "ifreedom.su" or "boovell.ru" => BrowserSnapshot($"https://{host}", "wordpress_logged_in_fixture=private-cookie"),
        "boosty.to" => Uri.EscapeDataString("{\"accessToken\":\"private-token\"}"),
        "books.yandex.ru" => "Session_id=private-cookie",
        _ => "private-token"
    };

    private sealed class Fixture
    {
        public readonly MemoryStorage Storage = new();
        public readonly MemoryPreferences Preferences = new();
        public readonly ToastService Toasts = new();
        public readonly Browser Browser = new();
        public readonly Handler Handler;
        public readonly CredentialStore Store;
        public readonly AccountAuthService Service;
        public readonly SiteMirrorRegistry Mirrors = new();
        public TimeSpan ClientTimeout = TimeSpan.FromSeconds(45);
        public Fixture(string response, OwnerDiagnosticsService owner = null)
        {
            Handler = new(response);
            Store = new(Storage, Preferences, Toasts);
            Service = new(Store, Browser, () => new HttpClient(Handler, disposeHandler: false) { Timeout = ClientTimeout }, ownerDiagnostics: owner, mirrors: Mirrors);
        }
    }

    private sealed class Browser : IAccountAuthorizationBrowser
    {
        public BrowserSessionRequest Request;
        public string Session = "private-browser-session";
        public bool Cancel;
        public int Authorizations;
        public TaskCompletionSource<bool> Release;
        public async Task<Uri> AuthorizeAsync(AccountAuthorizationRequest request, CancellationToken ct)
        {
            Authorizations++;
            if (Release != null) await Release.Task.WaitAsync(ct);
            if (Cancel) throw new OperationCanceledException();
            var state = request.AuthorizationUri.Query.TrimStart('?').Split('&').Single(value => value.StartsWith("state=", StringComparison.Ordinal));
            return new(request.CallbackUri.AbsoluteUri + "?code=private-code&" + state);
        }
        public async Task<string> CaptureSessionAsync(BrowserSessionRequest request, CancellationToken ct)
        {
            Request = request;
            if (Release != null) await Release.Task.WaitAsync(ct);
            if (Cancel) throw new OperationCanceledException();
            return Session;
        }
    }

    private sealed class Handler(string response) : HttpMessageHandler
    {
        public string Url, Sid, Cookies, StrokiToken, Authorization, SiteId, Referrer, Accept;
        public string FinalUrl;
        public string SetCookie;
        public Exception Failure;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public Func<int, HttpContent> ContentFactory;
        public int Calls;
        public HttpMethod Method;
        public bool NoCache;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (Failure != null) return Task.FromException<HttpResponseMessage>(Failure);
            Method = request.Method;
            NoCache = request.Headers.CacheControl?.NoCache == true && request.Headers.CacheControl.NoStore;
            Url = request.RequestUri.AbsoluteUri;
            Authorization = request.Headers.Authorization?.ToString();
            Referrer = request.Headers.Referrer?.AbsoluteUri;
            Accept = request.Headers.Accept.ToString();
            SiteId = request.Headers.TryGetValues("Site-Id", out var site) ? site.Single() : null;
            Sid = request.Headers.TryGetValues("Session-Id", out var sid) ? sid.Single() : null;
            Cookies = request.Headers.TryGetValues("Cookie", out var cookies) ? cookies.Single() : null;
            StrokiToken = request.Headers.TryGetValues("access-token", out var token) ? token.Single() : null;
            var result = new HttpResponseMessage(Status)
            {
                RequestMessage = FinalUrl == null ? request : new HttpRequestMessage(HttpMethod.Get, FinalUrl),
                Content = ContentFactory?.Invoke(Calls) ?? new StringContent(response, System.Text.Encoding.UTF8,
                    response.TrimStart().StartsWith('<') ? "text/html" : "application/json")
            };
            if (SetCookie != null) result.Headers.TryAddWithoutValidation("Set-Cookie", SetCookie);
            return Task.FromResult(result);
        }
    }

    private sealed class StalledContent : HttpContent
    {
        public StalledContent() => Headers.ContentType = new("application/json");
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context, CancellationToken ct)
        {
            Started.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }

    private sealed class MemoryStorage : ISecureStorage
    {
        public readonly Dictionary<string, string> Values = [];
        public Task<string> GetAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task SetAsync(string key, string value) { Values[key] = value; return Task.CompletedTask; }
        public bool Remove(string key) => Values.Remove(key);
    }
    private sealed class MemoryPreferences : IPreferences
    {
        public readonly Dictionary<string, string> Values = [];
        public T Get<T>(string key, T defaultValue, string sharedName = null)
            => Values.TryGetValue(key, out var value) ? (T)(object)value : defaultValue;
        public void Set<T>(string key, T value, string sharedName = null) => Values[key] = (string)(object)value;
    }

    private sealed class AutoSavedLogStorage : ILogStorage
    {
        public int SaveCalls;
        public byte[] Zip, Text;
        public string DestinationLabel => "Журналы";
        public Task<bool> EnsureWriteAccessAsync() => Task.FromResult(true);
        public async Task<IReadOnlyList<SavedFile>> SaveTreeAsync(string sourceDir, Func<SavedFile, SavedFile> decorate,
            CancellationToken cancellationToken = default, IProgress<StorageProgress> progress = null)
        {
            SaveCalls++;
            var files = new List<SavedFile>();
            foreach (var path in Directory.GetFiles(sourceDir))
            {
                var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
                if (Path.GetExtension(path) == ".zip") Zip = bytes;
                else Text = bytes;
                files.Add(decorate(new SavedFile { Name = Path.GetFileName(path), Uri = "memory://" + Path.GetFileName(path) }));
            }
            return files;
        }
        public Task<bool> PickFolderAsync() => throw new NotSupportedException();
        public void ResetFolder() => throw new NotSupportedException();
        public bool Exists(SavedFile file) => true;
        public bool Delete(SavedFile file) => throw new NotSupportedException();
        public bool Open(SavedFile file) => false;
        public void Share(IReadOnlyCollection<SavedFile> files) => throw new InvalidOperationException("Автоматическая отправка не разрешена.");
    }

    private sealed class UnusedLogStorage : ILogStorage
    {
        public string DestinationLabel => "Unused";
        public Task<bool> EnsureWriteAccessAsync() => throw new InvalidOperationException("Не ожидался экспорт из входа.");
        public Task<IReadOnlyList<SavedFile>> SaveTreeAsync(string sourceDir, Func<SavedFile, SavedFile> decorate,
            CancellationToken cancellationToken = default, IProgress<StorageProgress> progress = null)
            => throw new InvalidOperationException("Не ожидался экспорт из входа.");
        public Task<bool> PickFolderAsync() => throw new NotSupportedException();
        public void ResetFolder() => throw new NotSupportedException();
        public bool Exists(SavedFile file) => false;
        public bool Delete(SavedFile file) => throw new NotSupportedException();
        public bool Open(SavedFile file) => false;
        public void Share(IReadOnlyCollection<SavedFile> files) => throw new InvalidOperationException("Не ожидалась отправка из входа.");
    }
}

public sealed class BrowserFixtureGetter(BookGetterConfig config) : GetterBase(config)
{
    protected override Uri SystemUrl => new("https://browser-fixture.example/");
    public override Task<Book> Get(Uri url) => throw new NotSupportedException();
}
