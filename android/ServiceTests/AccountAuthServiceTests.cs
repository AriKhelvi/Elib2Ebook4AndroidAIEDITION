using System.Net;
using E2E.Droid.Services;
using Microsoft.Maui.Storage;

namespace ServiceTests;

public sealed class AccountAuthServiceTests
{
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

    private sealed class Fixture
    {
        public readonly MemoryStorage Storage = new();
        public readonly MemoryPreferences Preferences = new();
        public readonly Browser Browser = new();
        public readonly Handler Handler;
        public readonly CredentialStore Store;
        public readonly AccountAuthService Service;
        public Fixture(string response)
        {
            Handler = new(response);
            Store = new(Storage, Preferences, new ToastService());
            Service = new(Store, Browser, () => new HttpClient(Handler, disposeHandler: false));
        }
    }

    private sealed class Browser : IAccountAuthorizationBrowser
    {
        public BrowserSessionRequest Request;
        public string Session = "private-browser-session";
        public bool Cancel;
        public Task<Uri> AuthorizeAsync(AccountAuthorizationRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CaptureSessionAsync(BrowserSessionRequest request, CancellationToken ct)
        {
            Request = request;
            return Cancel ? Task.FromCanceled<string>(new(true)) : Task.FromResult(Session);
        }
    }

    private sealed class Handler(string response) : HttpMessageHandler
    {
        public string Url, Sid, Cookies;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Url = request.RequestUri.AbsoluteUri;
            Sid = request.Headers.TryGetValues("Session-Id", out var sid) ? sid.Single() : null;
            Cookies = request.Headers.TryGetValues("Cookie", out var cookies) ? cookies.Single() : null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response) });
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
}
