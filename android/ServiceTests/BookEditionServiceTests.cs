using System.Net;
using System.Reflection;
using E2E.Droid.Services;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;
using Microsoft.Extensions.Logging.Abstractions;

namespace ServiceTests;

public sealed class BookEditionServiceTests
{
    [Theory]
    [InlineData("https://books.yandex.ru/books/Text123", true)]
    [InlineData("https://books.yandex.ru/audiobooks/Audio123", true)]
    [InlineData("https://books.yandex.ru/serials/Serial123", true)]
    [InlineData("https://www.litres.ru/book/author/title-123/", true)]
    [InlineData("https://www.litres.ru/audiobook/123/", true)]
    [InlineData("https://litres.ru/123", true)]
    [InlineData("https://books.yandex.ru/comicbooks/Comic123", false)]
    [InlineData("https://books.yandex.ru/books/123/anything", false)]
    [InlineData("https://litres.ru.example.com/book/123", false)]
    [InlineData("https://user:password@litres.ru/book/123", false)]
    [InlineData("https://litres.ru:8443/book/123", false)]
    [InlineData("https://litres.ru/author/123", false)]
    [InlineData("https://example.test/books/123", false)]
    [InlineData("file:///tmp/book", false)]
    public void LookupIsOfferedOnlyForBookLinksOfSupportedProviders(string url, bool expected)
        => Assert.Equal(expected, BookEditionService.CanLookup(url));

    [Fact]
    public async Task PublicLookupNeverAuthorizesOrDownloadsContentAndClearsCredentials()
    {
        using var fixture = new Fixture();
        var options = fixture.Options();
        options.Login = "synthetic-login";
        options.Password = "synthetic-password";
        options.SiteSession = new("litres", "synthetic-session", "litres.ru");
        options.LitnetSessionProvider = (_, _) => throw new InvalidOperationException("Не должно быть запроса входа");
        var editions = await fixture.Lookup(options);

        Assert.Equal(2, editions.Count);
        Assert.Equal(1, EditionServiceFixtureGetter.LookupCalls);
        Assert.Null(options.Login);
        Assert.Null(options.Password);
        Assert.Null(options.SiteSession);
        Assert.Null(options.LitnetSessionProvider);
        Assert.True(options.NoChapters);
        Assert.True(options.NoImage);
        Assert.False(options.Additional);
        Assert.False(options.AllowAudioDownload);
        Assert.Empty(Directory.GetFiles(fixture.Root, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("https://evil.example/audiobook/456", BookContentKind.Audio)]
    [InlineData("http://litres.ru/audiobook/456", BookContentKind.Audio)]
    [InlineData("https://litres.ru:8443/audiobook/456", BookContentKind.Audio)]
    [InlineData("https://books.yandex.ru/audiobooks/456", BookContentKind.Audio)]
    [InlineData("https://litres.ru/book/456", BookContentKind.Audio)]
    [InlineData("https://litres.ru/audiobook/456", BookContentKind.Text)]
    public async Task UnexpectedProviderLinksCannotBecomeDownloadTargets(string url, BookContentKind kind)
    {
        using var fixture = new Fixture();
        EditionServiceFixtureGetter.Editions = [new(new Uri(url), kind, "Издание")];
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Lookup(fixture.Options()));
        Assert.Contains("некорректную ссылку", error.Message);
    }

    [Fact]
    public async Task MissingEditionsAreNotPresentedAsSuccessfulLookup()
    {
        using var fixture = new Fixture();
        EditionServiceFixtureGetter.Editions = [];
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Lookup(fixture.Options()));
    }

    [Fact]
    public async Task CancellationStopsMetadataLookupWithoutStartingDownload()
    {
        using var fixture = new Fixture();
        EditionServiceFixtureGetter.WaitForCancellation = true;
        using var cancellation = new CancellationTokenSource();
        var task = fixture.Lookup(fixture.Options(), cancellation.Token);
        await EditionServiceFixtureGetter.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ForegroundNotificationCancelsPublicEditionLookupWithoutReportingTimeout()
    {
        using var fixture = new Fixture();
        var previousData = FileSystem.AppDataDirectory;
        var previousCache = FileSystem.CacheDirectory;
        var previousPreferences = Preferences.Default;
        using var cancellation = new CancellationTokenSource();
        try
        {
            FileSystem.AppDataDirectory = FileSystem.CacheDirectory = fixture.Root;
            Preferences.Default = new RateLimitFixture.Preferences();
            EditionServiceFixtureGetter.WaitForCancellation = true;
            var manager = new DownloadManager(null, null, new RateLimitFixture.Platform(), null, new ToastService());
            var service = new BookEditionService(new AppSettings(), manager);
            var lookup = service.FindAsync("https://www.litres.ru/book/123/", cancellation.Token);
            await Task.WhenAny(EditionServiceFixtureGetter.Started.Task, lookup).WaitAsync(TimeSpan.FromSeconds(3));
            if (lookup.IsCompleted) await lookup;

            manager.CancelForegroundOperations();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.False(manager.IsBusy);
            Assert.False(cancellation.IsCancellationRequested);
        }
        finally
        {
            cancellation.Cancel();
            FileSystem.AppDataDirectory = previousData;
            FileSystem.CacheDirectory = previousCache;
            Preferences.Default = previousPreferences;
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly FieldInfo _types = typeof(GetterResolver).GetField("_getterTypes", BindingFlags.NonPublic | BindingFlags.Static)!;
        private readonly FieldInfo _probes = typeof(GetterResolver).GetField("_probes", BindingFlags.NonPublic | BindingFlags.Static)!;
        private readonly object _previous;
        private readonly object _previousProbes;
        public string Root { get; } = Directory.CreateTempSubdirectory("e2e-editions-service-").FullName;

        public Fixture()
        {
            _previous = _types.GetValue(null);
            _previousProbes = _probes.GetValue(null);
            _types.SetValue(null, new[] { typeof(EditionServiceFixtureGetter) });
            _probes.SetValue(null, null);
            EditionServiceFixtureGetter.Editions =
            [
                new(new("https://www.litres.ru/book/123/"), BookContentKind.Text, "Текст") { IsOriginal = true },
                new(new("https://www.litres.ru/audiobook/456/"), BookContentKind.Audio, "Аудио")
            ];
            EditionServiceFixtureGetter.LookupCalls = 0;
            EditionServiceFixtureGetter.WaitForCancellation = false;
            EditionServiceFixtureGetter.Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public Options Options() => new()
        {
            Url = ["https://www.litres.ru/book/123/"], Timeout = 10, DelayMode = 1,
            NoChapters = false, NoImage = false, Additional = true,
            TempPath = Path.Combine(Root, "tmp"), SavePath = Path.Combine(Root, "out")
        };

        public Task<IReadOnlyList<BookEdition>> Lookup(Options options, CancellationToken token = default)
            => BookEditionService.LookupAsync(options, NullLogger.Instance, token, configure: config =>
            {
                config.Client.Dispose();
                typeof(BookGetterConfig).GetProperty(nameof(BookGetterConfig.Client))!
                    .SetValue(config, new HttpClient(new NoRequestsHandler()));
            });

        public void Dispose()
        {
            _types.SetValue(null, _previous);
            _probes.SetValue(null, _previousProbes);
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }

        private sealed class NoRequestsHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
                => throw new InvalidOperationException("Проверка службы не должна скачивать содержимое");
        }
    }
}

public sealed class EditionServiceFixtureGetter(BookGetterConfig config) : GetterBase(config), IBookEditionProvider
{
    public static IReadOnlyList<BookEdition> Editions;
    public static int LookupCalls;
    public static bool WaitForCancellation;
    public static TaskCompletionSource Started;
    protected override Uri SystemUrl => new("https://www.litres.ru");
    public override Task Init() => Task.CompletedTask;
    public override Task Authorize() => throw new InvalidOperationException("Публичный поиск не должен выполнять вход");
    public override Task<Book> Get(Uri url) => throw new InvalidOperationException("Поиск версий не должен скачивать книгу");
    public override Task<Book> GetPreview(Uri url) => throw new InvalidOperationException("Поиск версий не должен скачивать предпросмотр");
    public async Task<IReadOnlyList<BookEdition>> GetEditionsAsync(Uri url)
    {
        LookupCalls++;
        Started.TrySetResult();
        if (WaitForCancellation) await Task.Delay(Timeout.InfiniteTimeSpan, Config.CancellationToken);
        return Editions;
    }
}
