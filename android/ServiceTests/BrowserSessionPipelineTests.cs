using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using E2E.Droid.Services;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;
using Microsoft.Extensions.Logging.Abstractions;

namespace ServiceTests;

public sealed class BrowserSessionPipelineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "e2e-browser-pipeline-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SavedBrowserAccountIsFrozenForJobUsesBrowserAuthorizationAndBuildsRealFb2()
    {
        using var fixture = new Fixture(_root);
        var first = await fixture.Accounts.SaveAccountAsync(BrowserSessionPipelineGetter.Host,
            new(null, null, new(BrowserSiteSession.Kind, Snapshot("first-private-cookie", "first-private-token"))), "Первый");
        var request = await fixture.Manager.CaptureAccountsAsync(new DownloadRequest
        {
            Urls = [BrowserSessionPipelineGetter.Site], Formats = ["fb2"]
        });
        await fixture.Accounts.SaveAccountAsync(BrowserSessionPipelineGetter.Host,
            new(null, null, new(BrowserSiteSession.Kind, Snapshot("second-private-cookie", "second-private-token"))), "Второй");
        var options = fixture.Options(request);
        var nextRequest = await fixture.Manager.CaptureAccountsAsync(new DownloadRequest
        {
            Urls = [BrowserSessionPipelineGetter.Site], Formats = ["fb2"]
        });
        var nextOptions = fixture.Options(nextRequest);
        Assert.NotEqual(options.AuthCachePath, nextOptions.AuthCachePath);
        Assert.NotEqual(options.ChapterCachePath, nextOptions.ChapterCachePath);
        Assert.NotEqual(options.SiteSession.AccessToken, nextOptions.SiteSession.AccessToken);
        Assert.Contains("session=second-private-cookie", BrowserSiteSession.FromSiteAuthSession(nextOptions.SiteSession).Scopes.Single().Cookie);
        var lines = new List<string>();

        var result = await BookPipeline.RunAsync(options, new CallbackLogger(lines.Add, debug: lines.Add), null, CancellationToken.None);

        Assert.Equal(first.Id, request.AccountSnapshots[BrowserSessionPipelineGetter.Host].Id);
        Assert.Equal(1, BrowserSessionPipelineGetter.BrowserCalls);
        Assert.Equal(0, BrowserSessionPipelineGetter.OrdinaryCalls);
        Assert.Equal(1, BrowserSessionPipelineGetter.GetCalls);
        Assert.Equal("first-private-cookie", BrowserSessionPipelineGetter.Cookie);
        AssertRealFb2(result);
        var exported = JsonSerializer.Serialize(request) + JsonSerializer.Serialize(options) + string.Join('\n', lines)
            + File.ReadAllText(Assert.Single(result.Files));
        foreach (var secret in new[] { "first-private-cookie", "first-private-token", "second-private-cookie", "second-private-token" })
            Assert.DoesNotContain(secret, exported);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdinaryCredentialsAndKnownSessionAdaptersKeepOrdinaryAuthorization(bool knownSession)
    {
        using var fixture = new Fixture(_root);
        var options = NewOptions();
        if (knownSession) options.SiteSession = new("fixture-known-adapter", "known-private-token", BrowserSessionPipelineGetter.Host);
        else { options.Login = "fixture-user"; options.Password = "private-password"; }

        var result = await BookPipeline.RunAsync(options, NullLogger.Instance, null, CancellationToken.None);

        Assert.Equal(1, BrowserSessionPipelineGetter.OrdinaryCalls);
        Assert.Equal(0, BrowserSessionPipelineGetter.BrowserCalls);
        Assert.Equal(1, BrowserSessionPipelineGetter.GetCalls);
        AssertRealFb2(result);
    }

    [Fact]
    public async Task CancellationDuringBrowserPreparationDoesNotDownloadOrBuildBook()
    {
        using var fixture = new Fixture(_root);
        BrowserSessionPipelineGetter.WaitForCancellation = true;
        var options = NewOptions();
        options.SiteSession = new(BrowserSiteSession.Kind, Snapshot("private-cookie", "private-token"), BrowserSessionPipelineGetter.Host);
        using var cancellation = new CancellationTokenSource();
        var task = BookPipeline.RunAsync(options, NullLogger.Instance, null, cancellation.Token);
        await BrowserSessionPipelineGetter.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, BrowserSessionPipelineGetter.BrowserCalls);
        Assert.Equal(0, BrowserSessionPipelineGetter.OrdinaryCalls);
        Assert.Equal(0, BrowserSessionPipelineGetter.GetCalls);
        Assert.Empty(Directory.EnumerateFiles(options.SavePath, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task UntrustedMirrorClearsBrowserSessionAndUsesAnonymousOrdinaryPath()
    {
        using var fixture = new Fixture(_root);
        var options = NewOptions();
        options.SiteSession = new(BrowserSiteSession.Kind, Snapshot("private-cookie", "private-token"), BrowserSessionPipelineGetter.Host);
        options.Login = "private-user";
        options.Password = "private-password";
        var mirror = new SiteMirrorRoute(new(BrowserSessionPipelineGetter.Site), new(BrowserSessionPipelineGetter.Origin),
            new("https://untrusted-mirror.example.test/"), false);

        var result = await BookPipeline.RunAsync(options, NullLogger.Instance, null, CancellationToken.None, mirror);

        Assert.Null(options.SiteSession);
        Assert.Null(options.Login);
        Assert.Null(options.Password);
        Assert.Equal(0, BrowserSessionPipelineGetter.BrowserCalls);
        Assert.Equal(1, BrowserSessionPipelineGetter.OrdinaryCalls);
        Assert.Null(BrowserSessionPipelineGetter.Cookie);
        AssertRealFb2(result);
    }

    private Options NewOptions() => new()
    {
        Url = [BrowserSessionPipelineGetter.Site], Format = ["fb2"], Timeout = 30,
        Additional = false, BookNamePattern = "browser-book", SavePath = Path.Combine(_root, "out"), TempPath = Path.Combine(_root, "tmp")
    };

    private static string Snapshot(string cookie, string token) => new BrowserSiteSession
    {
        SiteOrigin = BrowserSessionPipelineGetter.Origin, UserAgent = "fixture-browser/1",
        Scopes = [new BrowserSessionScope
        {
            Origin = BrowserSessionPipelineGetter.Origin, Cookie = "session=" + cookie,
            Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token }
        }]
    }.Serialize();

    private static void AssertRealFb2(BookJobResult result)
    {
        Assert.Equal(1, result.Info.Chapters);
        var path = Assert.Single(result.Files);
        Assert.EndsWith(".fb2", path);
        var xml = XDocument.Load(path);
        Assert.Equal("FictionBook", xml.Root.Name.LocalName);
        Assert.Contains(BrowserSessionPipelineGetter.Text, xml.Descendants().Single(node => node.Name.LocalName == "body").Value);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly FieldInfo Types = typeof(GetterResolver).GetField("_getterTypes", BindingFlags.Static | BindingFlags.NonPublic)!;
        private static readonly FieldInfo Probes = typeof(GetterResolver).GetField("_probes", BindingFlags.Static | BindingFlags.NonPublic)!;
        private readonly object _oldTypes = Types.GetValue(null), _oldProbes = Probes.GetValue(null);
        private readonly IPreferences _oldPreferences = Preferences.Default;
        private readonly string _oldData = FileSystem.AppDataDirectory;
        private readonly string _root;
        public readonly CredentialStore Accounts;
        public readonly DownloadManager Manager;

        public Fixture(string root)
        {
            _root = root;
            BrowserSessionPipelineGetter.Reset();
            Types.SetValue(null, new[] { typeof(BrowserSessionPipelineGetter) });
            Probes.SetValue(null, null);
            Preferences.Default = new RateLimitFixture.Preferences();
            FileSystem.AppDataDirectory = root;
            Accounts = new CredentialStore(new Secure(), Preferences.Default, new ToastService());
            Manager = new DownloadManager(new AppSettings(), null, null, null, new ToastService(), credentials: Accounts);
        }

        public Options Options(DownloadRequest request) => (Options)typeof(DownloadManager)
            .GetMethod("BuildOptions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(Manager, [request, BrowserSessionPipelineGetter.Site, _root]);

        public void Dispose()
        {
            Types.SetValue(null, _oldTypes);
            Probes.SetValue(null, _oldProbes);
            Preferences.Default = _oldPreferences;
            FileSystem.AppDataDirectory = _oldData;
        }
    }

    private sealed class Secure : ISecureStorage
    {
        private readonly Dictionary<string, string> _values = [];
        public Task<string> GetAsync(string key) => Task.FromResult(_values.GetValueOrDefault(key));
        public Task SetAsync(string key, string value) { _values[key] = value; return Task.CompletedTask; }
        public bool Remove(string key) => _values.Remove(key);
    }
}

/// <summary>Проверяет выбор авторизации на настоящем конвейере, не обращаясь к сайту.</summary>
public sealed class BrowserSessionPipelineGetter(BookGetterConfig config) : GetterBase(config)
{
    internal const string Host = "browser-pipeline.example.test", Origin = "https://" + Host + "/", Site = Origin + "book/1";
    internal const string Text = "Текст книги после выбранного способа авторизации.";
    internal static int OrdinaryCalls, BrowserCalls, GetCalls;
    internal static string Cookie;
    internal static bool WaitForCancellation;
    internal static TaskCompletionSource Started;
    protected override Uri SystemUrl => new(Origin);

    internal static void Reset()
    {
        OrdinaryCalls = BrowserCalls = GetCalls = 0;
        Cookie = null;
        WaitForCancellation = false;
        Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public override Task Authorize()
    {
        OrdinaryCalls++;
        return Task.CompletedTask;
    }

    public override async Task AuthorizeBrowserSession()
    {
        BrowserCalls++;
        Cookie = Config.GetBrowserCookie(new(Site), "session");
        Started.TrySetResult();
        if (WaitForCancellation) await Task.Delay(Timeout.Infinite, Config.CancellationToken);
    }

    public override Task<Book> Get(Uri url)
    {
        GetCalls++;
        Assert.Equal(1, OrdinaryCalls + BrowserCalls);
        return Task.FromResult(new Book(url)
        {
            Title = "Проверка сеанса", Author = new Author("Автор"),
            Chapters = [new Chapter { Title = "Глава", Content = "<p>" + Text + "</p>" }]
        });
    }
}
