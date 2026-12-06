using System.Reflection;
using System.Text.Json;
using E2E.Droid.Services;
using Elib2Ebook.DomainServices.Configs;

namespace ServiceTests;

public sealed class MangaLibAccountNamespaceTests
{
    private const string OrgBook = "https://mangalib.org/ru/manga/206--one-piece";

    [Fact]
    public async Task ExactOrgAndMeAccountsKeepIndependentLegacyIdsAndActiveChoices()
    {
        using var fixture = new Fixture();
        await fixture.Seed("mangalib.me", "old-me");
        await fixture.Seed("mangalib.org", "exact-org");
        var request = await fixture.Manager.CaptureAccountsAsync(new DownloadRequest
            { Urls = [OrgBook, OrgBook.Replace(".org/", ".me/")] });
        var org = fixture.Options(request, request.Urls[0]);
        var me = fixture.Options(request, request.Urls[1]);

        Assert.Equal("exact-org", org.Login);
        Assert.Equal("old-me", me.Login);
        Assert.NotEqual(org.AuthCachePath, me.AuthCachePath);
        Assert.Equal("mangalib.org", NewRecord(request).AccountHost);
        Assert.Equal("legacy", NewRecord(request).AccountId);
        Assert.Equal("mangalib.org", GetterResolver.CredentialHost(new Uri(OrgBook)));
        Assert.Equal("mangalib.me", GetterResolver.SiteHost(new Uri(OrgBook)));
        Assert.Equal("legacy", (await fixture.Credentials.GetActiveAccountAsync("mangalib.org")).Id);
        Assert.Equal("legacy", (await fixture.Credentials.GetActiveAccountAsync("mangalib.me")).Id);
        Assert.Equal(0, fixture.Secure.WritesAfterSeed);
    }

    [Fact]
    public async Task OldOrgHistoryKeepsMeNamespaceWhileNewHistoryUsesRecordedOrgNamespace()
    {
        using var fixture = new Fixture();
        await fixture.Seed("mangalib.me", "old-me");
        await fixture.Seed("mangalib.org", "exact-org");
        var record = new BookRecord
        {
            Url = OrgBook, AccountId = "legacy", Formats = ["cbz"], NoImage = true,
            Start = 2, End = 4, StartName = "Вторая", EndName = "Четвёртая"
        };
        var previous = DownloadRequest.FromHistory(record, "epub");
        Assert.Equal("mangalib.me", previous.AccountHostByUrl[OrgBook]);
        Assert.Equal("cbz", Assert.Single(previous.Formats));
        Assert.True(previous.NoImage);
        Assert.Equal(2, previous.Start);
        Assert.Equal(4, previous.End);
        Assert.Equal("Вторая", previous.StartName);
        Assert.Equal("Четвёртая", previous.EndName);
        var capturedOld = await fixture.Manager.CaptureAccountsAsync(previous);
        Assert.Equal("old-me", fixture.Options(capturedOld, OrgBook).Login);
        Assert.Equal("mangalib.me", NewRecord(capturedOld).AccountHost);

        record.AccountHost = "mangalib.org";
        var capturedNew = await fixture.Manager.CaptureAccountsAsync(DownloadRequest.FromHistory(record, "epub"));
        Assert.Equal("exact-org", fixture.Options(capturedNew, OrgBook).Login);
        Assert.Equal("mangalib.org", NewRecord(capturedNew).AccountHost);

        // Отсутствие именно записанного аккаунта не заменяется активным из соседнего домена.
        await fixture.Credentials.RemoveAccountAsync("mangalib.org", "legacy");
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Manager.CaptureAccountsAsync(
            DownloadRequest.FromHistory(record, "epub")));
    }

    [Fact]
    public async Task NewOrgRequestDoesNotFallbackToMeAndGenericCookieCannotUseLegacyAlias()
    {
        using var fixture = new Fixture();
        var cookies = new BrowserSiteSession
        {
            SiteOrigin = "https://mangalib.me",
            Scopes = [new BrowserSessionScope { Origin = "https://mangalib.me", Cookie = "session=private-cookie" }]
        };
        var saved = await fixture.Credentials.SaveAccountAsync("mangalib.me", new(null, null,
            new SiteSession(BrowserSiteSession.Kind, cookies.Serialize())));
        var exact = await fixture.Manager.CaptureAccountsAsync(new DownloadRequest { Urls = [OrgBook] });
        Assert.Null(fixture.Options(exact, OrgBook).SiteSession);
        Assert.Null(fixture.Options(exact, OrgBook).Login);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Manager.CaptureAccountsAsync(
            DownloadRequest.FromHistory(new BookRecord { Url = OrgBook, AccountId = saved.Id }, "epub")));
    }

    private static BookRecord NewRecord(DownloadRequest request) => (BookRecord)typeof(DownloadManager)
        .GetMethod("NewRecord", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [OrgBook, request]);

    private sealed class Fixture : IDisposable
    {
        private readonly IPreferences _previous = Preferences.Default;
        private readonly string _previousData = FileSystem.AppDataDirectory;
        public Secure Secure { get; } = new();
        public CredentialStore Credentials { get; }
        public DownloadManager Manager { get; }
        public Fixture()
        {
            Preferences.Default = new RateLimitFixture.Preferences();
            FileSystem.AppDataDirectory = Path.GetTempPath();
            Credentials = new(Secure, Preferences.Default, new ToastService());
            Manager = new(new AppSettings(), null, null, null, new ToastService(), credentials: Credentials);
        }
        public Task Seed(string host, string login)
        {
            Secure.Seed("cred:" + host, JsonSerializer.Serialize(new SiteCredential(login, "private-password")));
            return Task.CompletedTask;
        }
        public Options Options(DownloadRequest request, string url) => (Options)typeof(DownloadManager)
            .GetMethod("BuildOptions", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Manager, [request, url, Path.GetTempPath()]);
        public void Dispose() { Preferences.Default = _previous; FileSystem.AppDataDirectory = _previousData; }
    }

    private sealed class Secure : ISecureStorage
    {
        private readonly Dictionary<string, string> _values = [];
        public int WritesAfterSeed { get; private set; }
        public void Seed(string key, string value) => _values[key] = value;
        public Task<string> GetAsync(string key) => Task.FromResult(_values.GetValueOrDefault(key));
        public Task SetAsync(string key, string value) { WritesAfterSeed++; _values[key] = value; return Task.CompletedTask; }
        public bool Remove(string key) => _values.Remove(key);
    }
}
