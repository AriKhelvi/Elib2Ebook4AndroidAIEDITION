using System.Reflection;
using System.Text.Json;
using E2E.Droid.Services;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;

namespace ServiceTests;

public sealed class DownloadAccountSnapshotTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ExplicitEditionsDoNotDownloadAudioTwiceAndRememberChoiceForRetry(bool separate, bool images)
    {
        using var fixture = new Fixture();
        var settings = new AppSettings { Additional = true, AdditionalTypes = images ? ["audio", "images"] : ["audio"] };
        const string text = "https://books.yandex.ru/books/Text123";
        const string audio = "https://books.yandex.ru/audiobooks/Audio123";
        const string other = "https://author.today/work/123";
        var request = await fixture.Manager.CaptureAccountsAsync(new DownloadRequest
        {
            Urls = [text, audio, other], Formats = ["epub"], SeparateEditions = separate
        });
        var textOptions = fixture.Options(request, text);
        Assert.Equal(!separate, textOptions.AdditionalTypes.Contains(AdditionalTypeEnum.Audio));
        Assert.Equal(images, textOptions.AdditionalTypes.Contains(AdditionalTypeEnum.Images));
        Assert.Equal(!separate || images, textOptions.Additional);
        var audioOptions = fixture.Options(request, audio);
        Assert.Equal(new[] { FormatSupport.AudioZip }, audioOptions.Format);
        Assert.True(audioOptions.AllowAudioDownload);
        Assert.Contains(AdditionalTypeEnum.Audio, fixture.Options(request, other).AdditionalTypes);

        var create = typeof(DownloadManager).GetMethod("NewRecord", BindingFlags.Static | BindingFlags.NonPublic)!;
        var record = (BookRecord)create.Invoke(null, [text, request])!;
        var restored = JsonSerializer.Deserialize<BookRecord>(JsonSerializer.Serialize(record))!;
        var retry = await fixture.Manager.CaptureAccountsAsync(DownloadRequest.FromHistory(restored, "fb2"));
        Assert.Equal(separate, retry.SeparateEditions);
        Assert.Equal(!separate, fixture.Options(retry, text).AdditionalTypes.Contains(AdditionalTypeEnum.Audio));
        Assert.False(((BookRecord)create.Invoke(null, [other, request])!).SeparateEditions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoostyLinkedPostsChoiceSurvivesCaptureAndHistoryWithoutAffectingOtherSites(bool enabled)
    {
        using var fixture = new Fixture();
        const string post = "https://boosty.to/test/posts/f25f267e-97ba-4f1d-ade0-c7b69d485c70";
        const string other = "https://litres.ru/book/1";
        var settings = new AppSettings();
        Assert.False(settings.BoostyFollowPostLinks);
        settings.BoostyFollowPostLinks = enabled;
        var request = await fixture.Manager.CaptureAccountsAsync(new DownloadRequest
        {
            Urls = [post, other], Formats = ["epub"], BoostyFollowPostLinks = settings.BoostyFollowPostLinks
        });
        settings.BoostyFollowPostLinks = !enabled;
        Assert.Equal(enabled, fixture.Options(request, post).BoostyFollowPostLinks);
        Assert.False(fixture.Options(request, other).BoostyFollowPostLinks);

        var create = typeof(DownloadManager).GetMethod("NewRecord", BindingFlags.Static | BindingFlags.NonPublic)!;
        var record = (BookRecord)create.Invoke(null, [post, request])!;
        var restored = JsonSerializer.Deserialize<BookRecord>(JsonSerializer.Serialize(record))!;
        var retry = await fixture.Manager.CaptureAccountsAsync(DownloadRequest.FromHistory(restored, "fb2"));
        Assert.Equal(enabled, fixture.Options(retry, post).BoostyFollowPostLinks);
        Assert.False(((BookRecord)create.Invoke(null, [other, request])!).BoostyFollowPostLinks);
        Assert.False(DownloadRequest.FromHistory(new BookRecord { Url = post }, "epub").BoostyFollowPostLinks);
    }

    [Theory]
    [InlineData("https://boosty.to/test/posts/f25f267e-97ba-4f1d-ade0-c7b69d485c70?share=1#text", true)]
    [InlineData("https://boosty.to/test", false)]
    [InlineData("https://boosty.to.attacker.test/test/posts/f25f267e-97ba-4f1d-ade0-c7b69d485c70", false)]
    [InlineData("https://boosty.to/test/posts/not-a-post", false)]
    public void LinkedPostsOptionOnlyAppliesToBoostyPostLinks(string url, bool expected)
        => Assert.Equal(expected, DownloadRequest.IsBoostyPost(url));

    [Fact]
    public async Task MirrorChoiceIsFrozenAndAnonymousMirrorNeverReceivesAccount()
    {
        using var fixture = new Fixture();
        var before = SiteMirrorRegistry.Shared.Bindings;
        try
        {
            SiteMirrorRegistry.Shared.ReplaceBindings([new("mirror", "https://mangalib.me", "https://mirror.example", true, false)]);
            await fixture.Credentials.SaveAccountAsync("mangalib.me", new SiteCredential("user", "private-password"));
            var request = await fixture.Manager.CaptureAccountsAsync(new DownloadRequest
            {
                Urls = ["https://mirror.example/ru/manga/1", "https://mirror.example/ru/manga/1"], Formats = ["fb2"]
            });
            SiteMirrorRegistry.Shared.ReplaceBindings([]);
            Assert.Equal(2, request.Urls.Count);
            var options = fixture.Options(request, request.Urls[0]);
            Assert.Equal("https://mangalib.me/ru/manga/1", Assert.Single(options.Url));
            Assert.Equal("cbz", Assert.Single(options.Format));
            Assert.Null(options.Login);
            Assert.Null(options.Password);
            Assert.Null(options.SiteSession);
            Assert.Equal("mirror.example", request.MirrorByUrl[request.Urls[0]].MirrorOrigin.Host);
        }
        finally { SiteMirrorRegistry.Shared.ReplaceBindings(before); }
    }

    [Fact]
    public async Task SwitchingAccountDoesNotChangeRunningJobAndCachesAreSeparate()
    {
        using var fixture = new Fixture();
        var first = await fixture.Credentials.SaveAccountAsync("litres.ru", new SiteCredential("first", "password-first"));
        var request = new DownloadRequest { Urls = ["https://www.litres.ru/book/1"], Formats = ["epub"] };
        var captured = await fixture.Manager.CaptureAccountsAsync(request);
        await fixture.Credentials.SaveAccountAsync("litres.ru", new SiteCredential("second", "password-second"));
        var oldOptions = fixture.Options(captured, request.Urls[0]);
        var newOptions = fixture.Options(await fixture.Manager.CaptureAccountsAsync(request), request.Urls[0]);
        Assert.Equal("first", oldOptions.Login);
        Assert.Equal("second", newOptions.Login);
        Assert.NotEqual(oldOptions.ChapterCachePath, newOptions.ChapterCachePath);
        Assert.NotEqual(oldOptions.AuthCachePath, newOptions.AuthCachePath);
        Assert.DoesNotContain("password", oldOptions.AuthCachePath);
        Assert.Equal(first.Id, captured.AccountSnapshots["litres.ru"].Id);
        Assert.DoesNotContain("password", JsonSerializer.Serialize(captured));
    }

    [Fact]
    public async Task ManualCredentialsAreNotSentToAnotherSiteInSameBatch()
    {
        using var fixture = new Fixture();
        var request = await fixture.Manager.CaptureAccountsAsync(new DownloadRequest
        {
            Urls = ["https://first.example/book", "https://second.example/book"],
            Login = "manual-user", Password = "manual-password", CredentialHost = "first.example"
        });
        Assert.Equal("manual-user", fixture.Options(request, request.Urls[0]).Login);
        var other = fixture.Options(request, request.Urls[1]);
        Assert.Null(other.Login);
        Assert.Null(other.Password);
        Assert.Null(other.SiteSession);
        Assert.DoesNotContain("manual-password", JsonSerializer.Serialize(request));
    }

    [Fact]
    public async Task RetryUsesRecordedAccountAndNeverReplacesDeletedAccountWithActiveOne()
    {
        using var fixture = new Fixture();
        var first = await fixture.Credentials.SaveAccountAsync("litres.ru", new SiteCredential("first", "secret1"));
        await fixture.Credentials.SaveAccountAsync("litres.ru", new SiteCredential("second", "secret2"));
        var request = new DownloadRequest
        {
            Urls = ["https://litres.ru/book/1"],
            AccountIdByHost = new Dictionary<string, string> { ["litres.ru"] = first.Id }
        };
        Assert.Equal("first", fixture.Options(await fixture.Manager.CaptureAccountsAsync(request), request.Urls[0]).Login);
        await fixture.Credentials.RemoveAccountAsync("litres.ru", first.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Manager.CaptureAccountsAsync(request));
    }

    [Fact]
    public async Task CapturedBrowserTokenKeepsItsSiteAndIsExcludedFromJson()
    {
        using var fixture = new Fixture();
        await fixture.Credentials.SaveAccountAsync("books.yandex.ru", new SiteCredential(null, null,
            new SiteSession("yandex", "token-private")));
        var request = await fixture.Manager.CaptureAccountsAsync(new DownloadRequest { Urls = ["https://books.yandex.ru/audiobooks/test"] });
        var options = fixture.Options(request, request.Urls[0]);
        Assert.Equal("token-private", options.SiteSession.AccessToken);
        Assert.Equal("books.yandex.ru", options.SiteSession.Host);
        Assert.DoesNotContain("token-private", JsonSerializer.Serialize(request));
        Assert.DoesNotContain("token-private", JsonSerializer.Serialize(options));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly IPreferences _old = Preferences.Default;
        private readonly string _oldData = FileSystem.AppDataDirectory;
        public readonly CredentialStore Credentials;
        public readonly DownloadManager Manager;
        public Fixture()
        {
            Preferences.Default = new RateLimitFixture.Preferences();
            FileSystem.AppDataDirectory = Path.GetTempPath();
            Credentials = new CredentialStore(new Secure(), Preferences.Default, new ToastService());
            Manager = new DownloadManager(new AppSettings(), null, null, null, new ToastService(), credentials: Credentials);
        }
        public Options Options(DownloadRequest request, string url) => (Options)typeof(DownloadManager)
            .GetMethod("BuildOptions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(Manager, [request, url, Path.GetTempPath()]);
        public void Dispose() { Preferences.Default = _old; FileSystem.AppDataDirectory = _oldData; }
    }

    private sealed class Secure : ISecureStorage
    {
        private readonly Dictionary<string, string> _values = [];
        public Task<string> GetAsync(string key) => Task.FromResult(_values.GetValueOrDefault(key));
        public Task SetAsync(string key, string value) { _values[key] = value; return Task.CompletedTask; }
        public bool Remove(string key) => _values.Remove(key);
    }
}
