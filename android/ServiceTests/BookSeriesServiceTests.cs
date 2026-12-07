using System.Reflection;
using E2E.Droid.Services;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;
using Microsoft.Extensions.Logging.Abstractions;

namespace ServiceTests;

public sealed class BookSeriesServiceTests
{
    [Fact]
    public async Task PublicDiscoveryClearsCredentialsAndOnlyInitializesMetadataProvider()
    {
        using var fixture = new Fixture();
        var options = fixture.Options("book/1");
        options.Login = "synthetic-login";
        options.Password = "synthetic-password";
        options.SiteSession = new("litres", "synthetic-session", "series.test");
        options.AuthCachePath = "must-not-be-read";
        options.LitnetSessionProvider = (_, _) => throw new InvalidOperationException("No login is allowed");
        var links = await fixture.Find(options);

        Assert.Equal(new[] { "Первый цикл", "Второй цикл" }, links.Select(link => link.Title));
        Assert.Equal(0, SeriesServiceFixtureGetter.InitCalls);
        Assert.Equal(1, SeriesServiceFixtureGetter.FindCalls);
        Assert.Equal(0, SeriesServiceFixtureGetter.GetSeriesCalls);
        Assert.Null(options.Login);
        Assert.Null(options.Password);
        Assert.Null(options.SiteSession);
        Assert.Null(options.AuthCachePath);
        Assert.Null(options.LitnetSessionProvider);
        Assert.True(options.NoChapters);
        Assert.True(options.NoImage);
        Assert.False(options.Additional);
        Assert.False(options.AllowAudioDownload);
        Assert.Empty(Directory.GetFiles(fixture.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void SeriesRoutingIsExplicitAndOrdinaryDownloadRejectsSeriesUrl()
    {
        using var fixture = new Fixture();
        var series = new Uri("https://series.test/series/1");
        Assert.True(GetterResolver.CanGetSeries(series));
        Assert.True(GetterResolver.IsSeriesUrl(series));
        Assert.False(GetterResolver.IsSupported(series));
        Assert.True(GetterResolver.IsSupported(new("https://series.test/book/1")));
        using var config = new BookGetterConfig(new Options(), null, null, null, NullLogger.Instance);
        Assert.Throws<ArgumentException>(() => GetterResolver.Create(config, series));
        Assert.Equal(0, SeriesServiceFixtureGetter.InitCalls);
    }

    [Fact]
    public async Task DownloadManagerRejectsSeriesBeforePermissionsCredentialsOrContent()
    {
        using var fixture = new Fixture();
        var previousData = FileSystem.AppDataDirectory;
        try
        {
            FileSystem.AppDataDirectory = fixture.Root;
            var toasts = new ToastService();
            // Null dependencies ensure the guard runs before storage, permission and account access.
            var manager = new DownloadManager(null, null, null, null, toasts);
            var started = await manager.StartAsync(new DownloadRequest { Urls = ["https://series.test/series/1"], Formats = ["epub"] });
            Assert.False(started);
            Assert.False(manager.IsRunning);
            Assert.Contains(toasts.Toasts, toast => toast.Kind == ToastKind.Error && toast.Text.Contains("выберите книги"));
            Assert.Equal(0, SeriesServiceFixtureGetter.InitCalls);
            Assert.Empty(Directory.GetFiles(fixture.Root, "*", SearchOption.AllDirectories));
        }
        finally { FileSystem.AppDataDirectory = previousData; }
    }

    [Fact]
    public async Task SeriesOrderNumbersAndWarningsArePreservedWithoutSorting()
    {
        using var fixture = new Fixture();
        var expected = new[] { Book("3", "3"), Book("1", "1.5"), Book("10", null) };
        SeriesServiceFixtureGetter.Result = new(SeriesServiceFixtureGetter.Link, expected, true)
        {
            ExpectedCount = 3,
            Warnings = ["Сайт не указал место одной книги в серии."]
        };
        var series = await fixture.Get();
        Assert.Equal(expected, series.Books);
        Assert.Equal(SeriesServiceFixtureGetter.Result.Warnings, series.Warnings);
        Assert.Equal(0, SeriesServiceFixtureGetter.InitCalls);
        Assert.Equal(1, SeriesServiceFixtureGetter.GetSeriesCalls);
        Assert.Equal(0, SeriesServiceFixtureGetter.FindCalls);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 3)]
    [InlineData(true, -1)]
    public async Task PartialOrCountMismatchNeverReachesSelection(bool complete, int expected)
    {
        using var fixture = new Fixture();
        SeriesServiceFixtureGetter.Result = new(SeriesServiceFixtureGetter.Link, [Book("1"), Book("2")], complete)
        { ExpectedCount = expected };
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Get());
    }

    [Fact]
    public async Task UnsupportedEditionsRemainInFullCountButAreExcludedFromDownloadSelection()
    {
        using var fixture = new Fixture();
        var pdf = new SeriesBook(new("https://series.test/pdf/3"), "PDF") { UnsupportedReason = "PDF пока не поддерживается" };
        SeriesServiceFixtureGetter.Result = new(SeriesServiceFixtureGetter.Link, [Book("1"), pdf, Book("2")], true)
        { ExpectedCount = 3 };
        var series = await fixture.Get();
        Assert.Equal(3, series.Books.Count);
        Assert.Equal(pdf, series.Books[1]);
        var form = new FormState();
        form.ApplySeriesSelection(new(series.Series, series.Books));
        Assert.Equal("https://series.test/book/1\nhttps://series.test/book/2", form.Urls);
    }

    [Fact]
    public async Task DuplicatesAreRemovedWithoutReorderingButCannotHideMissingBooks()
    {
        using var fixture = new Fixture();
        SeriesServiceFixtureGetter.Result = new(SeriesServiceFixtureGetter.Link, [Book("2"), Book("1"), Book("2")], true)
        { ExpectedCount = 2 };
        Assert.Equal(new[] { Book("2"), Book("1") }, (await fixture.Get()).Books);
        SeriesServiceFixtureGetter.Result = SeriesServiceFixtureGetter.Result with { ExpectedCount = 3 };
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Get());
    }

    [Theory]
    [InlineData("https://evil.example/book/1")]
    [InlineData("http://series.test/book/1")]
    [InlineData("https://series.test:8443/book/1")]
    [InlineData("https://user:password@series.test/book/1")]
    [InlineData("https://series.test/series/2")]
    [InlineData("https://series.test/unknown/1")]
    public async Task ProviderCannotTurnUnexpectedLinksIntoDownloadTargets(string url)
    {
        using var fixture = new Fixture();
        SeriesServiceFixtureGetter.Result = new(SeriesServiceFixtureGetter.Link, [new(new Uri(url), "Книга")], true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Get());
    }

    [Fact]
    public async Task OversizedResponsesAreRejectedBeforeSelection()
    {
        using var fixture = new Fixture();
        SeriesServiceFixtureGetter.Result = new(SeriesServiceFixtureGetter.Link,
            Enumerable.Range(1, BookSeriesLimits.MaximumBooks + 1).Select(i => Book(i.ToString())).ToArray(), true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Get());
        SeriesServiceFixtureGetter.Links = Enumerable.Range(1, BookSeriesLimits.MaximumSeries + 1)
            .Select(i => new BookSeriesLink(new($"https://series.test/series/{i}"), i.ToString())).ToArray();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Find(fixture.Options("book/1")));
    }

    [Fact]
    public async Task CancellationStopsLookupWithoutCreatingContentFiles()
    {
        using var fixture = new Fixture();
        SeriesServiceFixtureGetter.WaitForCancellation = true;
        using var cancellation = new CancellationTokenSource();
        var lookup = fixture.Get(cancellation.Token);
        await SeriesServiceFixtureGetter.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void SelectionResetsChapterRangeAndUsesOneTextFormatWithoutChangingDownloadOrder()
    {
        var form = new FormState
        {
            StartNum = "2", EndNum = "5", StartName = "начало", EndName = "конец", ShowRange = true, RangeByName = true
        };
        var books = new[]
        {
            new SeriesBook(new("https://www.litres.ru/audiobook/123/"), "Аудио"),
            new SeriesBook(new("https://www.litres.ru/book/456/"), "Текст 1"),
            new SeriesBook(new("https://books.yandex.ru/comicbooks/Comic123"), "Комикс"),
            new SeriesBook(new("https://www.litres.ru/book/789/"), "Текст 2")
        };
        form.ApplySeriesSelection(new(new(new("https://www.litres.ru/series/test-1/"), "Цикл"), books));
        Assert.True(form.SeriesSelectionActive);
        Assert.True(form.SeparateEditions);
        Assert.Equal("Цикл", form.SelectedSeriesTitle);
        Assert.Equal(books.Select(book => book.Url.AbsoluteUri), Formatting.ParseUrls(form.Urls));
        Assert.Equal(books[1].Url.AbsoluteUri, form.FormatContextUrl());
        Assert.Equal(string.Empty, form.StartNum);
        Assert.Equal(string.Empty, form.EndNum);
        Assert.Equal(string.Empty, form.StartName);
        Assert.Equal(string.Empty, form.EndName);
        Assert.False(form.ShowRange);
        Assert.False(form.RangeByName);
        var formats = form.SeriesFormats("fb2");
        Assert.Equal(FormatSupport.AudioZip, formats[books[0].Url.AbsoluteUri]);
        Assert.Equal("fb2", formats[books[1].Url.AbsoluteUri]);
        Assert.Equal("cbz", formats[books[2].Url.AbsoluteUri]);
        Assert.Equal("fb2", formats[books[3].Url.AbsoluteUri]);
        form.ResetSeriesSelection();
        Assert.False(form.SeriesSelectionActive);
        Assert.Null(form.SelectedSeriesTitle);
    }

    [Fact]
    public async Task ForegroundNotificationCancelsPublicSeriesLookupWithoutReportingTimeout()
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
            SeriesServiceFixtureGetter.WaitForCancellation = true;
            var manager = new DownloadManager(null, null, new RateLimitFixture.Platform(), null, new ToastService());
            var service = new BookSeriesService(new AppSettings(), manager);
            var lookup = service.GetAsync("https://series.test/series/1", cancellation.Token);
            await Task.WhenAny(SeriesServiceFixtureGetter.Started.Task, lookup).WaitAsync(TimeSpan.FromSeconds(3));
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

    private static SeriesBook Book(string id, string number = null)
        => new(new($"https://series.test/book/{id}"), "Книга " + id) { NumberLabel = number };

    private sealed class Fixture : IDisposable
    {
        private readonly FieldInfo _types = typeof(GetterResolver).GetField("_getterTypes", BindingFlags.NonPublic | BindingFlags.Static)!;
        private readonly FieldInfo _probes = typeof(GetterResolver).GetField("_probes", BindingFlags.NonPublic | BindingFlags.Static)!;
        private readonly object _previousTypes;
        private readonly object _previousProbes;
        public string Root { get; } = Directory.CreateTempSubdirectory("e2e-series-service-").FullName;

        public Fixture()
        {
            _previousTypes = _types.GetValue(null);
            _previousProbes = _probes.GetValue(null);
            _types.SetValue(null, new[] { typeof(SeriesServiceFixtureGetter) });
            _probes.SetValue(null, null);
            SeriesServiceFixtureGetter.InitCalls = SeriesServiceFixtureGetter.FindCalls = SeriesServiceFixtureGetter.GetSeriesCalls = 0;
            SeriesServiceFixtureGetter.WaitForCancellation = false;
            SeriesServiceFixtureGetter.Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            SeriesServiceFixtureGetter.Links = [SeriesServiceFixtureGetter.Link, new(new("https://series.test/series/2"), "Второй цикл")];
            SeriesServiceFixtureGetter.Result = new(SeriesServiceFixtureGetter.Link, [Book("1"), Book("2")], true) { ExpectedCount = 2 };
        }

        public Options Options(string path) => new()
        {
            Url = ["https://series.test/" + path], Timeout = 10, DelayMode = 1,
            NoChapters = false, NoImage = false, Additional = true,
            TempPath = Path.Combine(Root, "tmp"), SavePath = Path.Combine(Root, "out")
        };

        public Task<IReadOnlyList<BookSeriesLink>> Find(Options options)
            => BookSeriesService.LookupLinksAsync(options, NullLogger.Instance, default, configure: Configure);
        public Task<BookSeries> Get(CancellationToken token = default)
            => BookSeriesService.LookupSeriesAsync(Options("series/1"), NullLogger.Instance, token, configure: Configure);
        private static void Configure(BookGetterConfig config)
        {
            config.Client.Dispose();
            typeof(BookGetterConfig).GetProperty(nameof(BookGetterConfig.Client))!
                .SetValue(config, new HttpClient(new NoRequestsHandler()));
        }

        public void Dispose()
        {
            _types.SetValue(null, _previousTypes);
            _probes.SetValue(null, _previousProbes);
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
        private sealed class NoRequestsHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
                => throw new InvalidOperationException("Service fixture must not request book content");
        }
    }
}

public sealed class SeriesServiceFixtureGetter(BookGetterConfig config) : GetterBase(config), IBookSeriesProvider
{
    public static readonly BookSeriesLink Link = new(new("https://series.test/series/1"), "Первый цикл");
    public static IReadOnlyList<BookSeriesLink> Links;
    public static BookSeries Result;
    public static int InitCalls, FindCalls, GetSeriesCalls;
    public static bool WaitForCancellation;
    public static TaskCompletionSource Started;
    protected override Uri SystemUrl => new("https://series.test");
    public override Task Init() { InitCalls++; return Task.CompletedTask; }
    public override Task Authorize() => throw new InvalidOperationException("Public series lookup must not authorize");
    public override Task<Book> Get(Uri url) => throw new InvalidOperationException("Series lookup must not download content");
    public override Task<Book> GetPreview(Uri url) => throw new InvalidOperationException("Series lookup must not download previews");
    public bool CanGetSeries(Uri url) => url.Host == "series.test" &&
        (url.AbsolutePath.StartsWith("/book/", StringComparison.Ordinal) || url.AbsolutePath.StartsWith("/series/", StringComparison.Ordinal));
    public bool IsSeriesUrl(Uri url) => CanGetSeries(url) && url.AbsolutePath.StartsWith("/series/", StringComparison.Ordinal);
    public Task<IReadOnlyList<BookSeriesLink>> FindSeriesAsync(Uri url) { FindCalls++; return Task.FromResult(Links); }
    public async Task<BookSeries> GetSeriesAsync(Uri url)
    {
        GetSeriesCalls++;
        Started.TrySetResult();
        if (WaitForCancellation) await Task.Delay(Timeout.InfiniteTimeSpan, Config.CancellationToken);
        return Result;
    }
}
