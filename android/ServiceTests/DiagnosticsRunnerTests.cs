using System.Reflection;
using System.Text.Json;
using E2E.Droid.Services;
using Elib2Ebook.DomainServices.Misc;

namespace ServiceTests;

public sealed class DiagnosticsRunnerTests : IDisposable
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "e2e-diagnostics-tests-" + Guid.NewGuid().ToString("N"));
    private readonly CapturingStorage _storage = new();
    private readonly FakePlatform _platform = new();
    private readonly ToastService _toasts = new();

    public DiagnosticsRunnerTests()
    {
        FileSystem.CacheDirectory = Path.Combine(_root, "cache");
        FileSystem.AppDataDirectory = Path.Combine(_root, "data");
        Preferences.Default = new FakePreferences();
    }

    [Fact]
    public async Task CancellationBeforeFirstStepStillSavesAnIncompleteReportWithoutSuccessToast()
    {
        var runner = CreateRunner();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        // Ни одного шага с сетью: воспроизводим отмену до запуска фонового задания.
        await InvokeAsync(runner, "RunAsync", cancellation.Token, false);

        Assert.NotNull(runner.Result);
        Assert.Equal("Остановлено", runner.Status);
        Assert.Contains("останов", runner.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("останов", _storage.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("# Проблем нет", _storage.Text);
        Assert.DoesNotContain("всё в порядке", _storage.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_toasts.Toasts, toast => toast.Kind == ToastKind.Success);
        Assert.NotEmpty(_toasts.Toasts);
        Assert.False(_storage.CancellationWasRequested);
        Assert.False((bool)typeof(DiagnosticsRunner).GetField("_completed", PrivateInstance)!.GetValue(runner)!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiagnosticReportGoesToBooksSubfolderAndDownloadLogKeepsItsOwnFolder(bool allSites)
    {
        var books = new CapturingStorage { DestinationLabel = "SD/Books" };
        var logs = new CapturingStorage { DestinationLabel = "Internal/Logs" };
        var settings = new AppSettings();
        var downloads = new DownloadManager(settings, books, _platform, null, _toasts);
        var runner = new DiagnosticsRunner(settings, books, _platform, downloads, _toasts, logs);
        using var stop = new CancellationTokenSource();
        stop.Cancel();

        await InvokeAsync(runner, "RunAsync", stop.Token, allSites);

        Assert.Equal(1, books.SaveCalls);
        Assert.Equal(0, logs.SaveCalls);
        Assert.Equal("diagnostics", runner.Result.Folder);
        Assert.Matches(@"^E2E4A-0\.2\.1-dev\.test-\d{8}-\d{6}\.txt$", runner.Result.Name);
        Assert.Equal($"SD/Books/diagnostics/{runner.Result.Name}", runner.ResultLocation);
        Assert.False(books.CancellationWasRequested);
        Assert.Contains("# Итог:", books.Text);
        Assert.Contains("Сценарий не завершён", books.Text);
        if (allSites) Assert.Contains("# Итог по сайтам/примерам:", books.Text);
        Assert.False(Directory.Exists(books.LastSourceDir));
        Assert.Contains(_toasts.Toasts, toast => toast.Text.Contains(runner.ResultLocation));

        var savedLocation = runner.ResultLocation;
        books.DestinationLabel = "Other/Books";
        Assert.Equal(savedLocation, runner.ResultLocation);
        var downloadLog = await runner.SaveDownloadLogAsync();
        Assert.Equal(1, books.SaveCalls);
        Assert.Equal(1, logs.SaveCalls);
        Assert.Equal(string.Empty, downloadLog.Folder);
        Assert.Matches(@"^E2E4A-0\.2\.1-dev\.test-\d{8}-\d{6}\.txt$", downloadLog.Name);
    }

    [Fact]
    public async Task MissingBookFolderKeepsReportCopyableWithoutClaimingSaveOrUsingLogFolder()
    {
        var books = new CapturingStorage { SaveError = new IOException("SD unavailable") };
        var logs = new CapturingStorage();
        var settings = new AppSettings();
        var downloads = new DownloadManager(settings, books, _platform, null, _toasts);
        var runner = new DiagnosticsRunner(settings, books, _platform, downloads, _toasts, logs);
        using var stop = new CancellationTokenSource();
        stop.Cancel();

        await InvokeAsync(runner, "RunAsync", stop.Token, true);

        Assert.Null(runner.Result);
        Assert.Null(runner.ResultLocation);
        Assert.Contains("diagnostics", runner.Summary);
        Assert.Contains("не сохранился", runner.Summary);
        Assert.Contains(runner.ReportLines, line => line.Contains("# Итог по сайтам/примерам:"));
        Assert.Equal(0, logs.SaveCalls);
        Assert.DoesNotContain(_toasts.Toasts, toast => toast.Kind == ToastKind.Success);
        Assert.False(Directory.Exists(books.LastSourceDir));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TlsRateLimitSkipsLaterBookOnMirrorButAllowsAnotherSite(bool alternativeTls)
    {
        using var fixture = RateLimitFixture.Use();
        var runner = CreateRunner();
        var probe = alternativeTls
            ? new TlsProbeResult { Tls12HttpStatusCode = 429 }
            : new TlsProbeResult { Ok = true, HttpStatusCode = 429 };
        Invoke(runner, "RecordProbeRateLimit", RateLimitFixture.Site, probe);

        await InvokeAsync(runner, "RunDownloadProbeAsync", "Зеркало", RateLimitFixture.Mirror + "/next", 1, 1, CancellationToken.None);

        Assert.Empty(RateLimitFixture.Requests);
        Assert.Contains(runner.Log, line => line.Contains("[skip]") && line.Contains("HTTP 429"));
        Assert.Equal(1, typeof(DiagnosticsRunner).GetField("_skipped", PrivateInstance)!.GetValue(runner));
        await InvokeAsync(runner, "RunDownloadProbeAsync", "Другой сайт", RateLimitFixture.Other + "/next", 1, 1, CancellationToken.None);
        Assert.Contains(RateLimitFixture.Other + "/next", RateLimitFixture.Requests);
        Assert.Equal(0, typeof(DiagnosticsRunner).GetField("_failed", PrivateInstance)!.GetValue(runner));
    }

    [Fact]
    public async Task DownloadProbeRateLimitSkipsFollowingAliasAndNewRunClearsTheLimit()
    {
        using var fixture = RateLimitFixture.Use();
        var runner = CreateRunner();
        await InvokeAsync(runner, "RunDownloadProbeAsync", "Первая книга", RateLimitFixture.Site + "/limited", 1, 1, CancellationToken.None);
        var requestsAfterFailure = RateLimitFixture.Requests.Count;
        Assert.True(requestsAfterFailure > 0);

        await InvokeAsync(runner, "RunDownloadProbeAsync", "Следующая книга", RateLimitFixture.Mirror + "/next", 1, 1, CancellationToken.None);

        Assert.Equal(requestsAfterFailure, RateLimitFixture.Requests.Count);
        Assert.Contains(runner.Log, line => line.Contains("[skip]") && line.Contains("HTTP 429"));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        // Начало нового запуска сбрасывает лимит; отмена до первого шага исключает сеть из теста.
        await InvokeAsync(runner, "RunAsync", cancelled.Token, false);
        var scope = (SiteRateLimitScope)typeof(DiagnosticsRunner).GetField("_rateLimits", PrivateInstance)!.GetValue(runner)!;
        Assert.False(scope.TryGetReason(RateLimitFixture.Mirror + "/next", out _));
    }

    [Fact]
    public async Task OldDeviceStepSkipsRateLimitedNetworkProbeButStillChecksForgedCertificate()
    {
        var runner = CreateRunner();
        Invoke(runner, "RecordProbeRateLimit", "https://author.today/", new TlsProbeResult { Ok = true, HttpStatusCode = 429 });
        using var stop = new CancellationTokenSource();
        stop.Cancel();

        // Отменённый токен не должен дойти до сетевого вызова; локальные проверки продолжаются.
        await InvokeAsync(runner, "StepOldDeviceAsync", stop.Token);

        Assert.Contains(runner.Log, line => line.Contains("[skip]") && line.Contains("author.today") && line.Contains("HTTP 429"));
        Assert.Contains(runner.Log, line => line.Contains("подставной сертификат отклонён"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ComicDownloadProbeChecksCbzPagesWithoutRequiringTextEvenWhenImagesSettingIsOff(bool invalidImage)
    {
        using var fixture = new DiagnosticComicResolverScope();
        var settings = new AppSettings { Images = false, BookNamePattern = "diagnostic-comic" };
        var downloads = new DownloadManager(settings, _storage, _platform, null, _toasts);
        var runner = new DiagnosticsRunner(settings, _storage, _platform, downloads, _toasts, _storage);
        var url = "https://mangalib.me/ru/manga/" + (invalidImage ? "invalid" : "valid");

        await InvokeAsync(runner, "RunDownloadProbeAsync", "Пробный комикс", url, 1, 1, CancellationToken.None);

        Assert.Contains(runner.Log, line => line.Contains(".cbz: файлов 1"));
        Assert.Contains(runner.Log, line => line.Contains("CBZ: изображений 1"));
        Assert.Contains(runner.Log, line => line.Contains(invalidImage ? "[FAIL]" : "[ok]") &&
            line.Contains($"CBZ: неверных сигнатур изображений {(invalidImage ? 1 : 0)}"));
        Assert.DoesNotContain(runner.Log, line => line.Contains("FB2 + EPUB") || line.Contains("есть непустые главы") || line.Contains("созданы оба формата"));
        Assert.Equal(invalidImage ? 1 : 0, typeof(DiagnosticsRunner).GetField("_failed", PrivateInstance)!.GetValue(runner));
        Assert.Equal(0, typeof(DiagnosticsRunner).GetField("_warnings", PrivateInstance)!.GetValue(runner));
        Assert.Contains(runner.Log, line => line.Contains("временные книги удалены"));
        AssertValidationSummary(runner, invalidImage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SiteProbeStructuredSummaryMatchesArchiveValidation(bool invalidImage)
    {
        using var fixture = new DiagnosticComicResolverScope();
        var runner = CreateRunner();
        var item = new SiteDiagnosticCase("comic", "mangalib.me",
            "https://mangalib.me/ru/manga/" + (invalidImage ? "invalid" : "valid"), null, null, Images: true);

        var outcome = await (Task<SiteProbeOutcome>)Invoke(runner, "RunSiteProbeAsync", item, CancellationToken.None);

        Assert.Equal(invalidImage ? SiteDiagnosticStatus.Error : SiteDiagnosticStatus.Ok, outcome.Status);
        AssertValidationSummary(runner, invalidImage);
    }

    [Fact]
    public void CancellationAfterPipelineDuringOutputCheckDoesNotKeepCompletedSummary()
    {
        var report = new OperationReport();
        report.SetStage(DownloadStage.Completed); // Конвейер уже собрал файл, но диагностика ещё не проверила его.
        using var stop = new CancellationTokenSource();
        Func<IReadOnlyList<DiagnosticCheck>> checkOutput = () =>
        {
            Assert.Equal(DownloadStage.Validation, report.Stage);
            stop.Cancel();
            return [new(true, "Проверка файла")];
        };
        var method = typeof(DiagnosticsRunner).GetMethod("CheckProbeOutput", BindingFlags.Static | BindingFlags.NonPublic)!;

        var error = Assert.Throws<TargetInvocationException>(() => method.Invoke(null, [report, checkOutput, stop.Token]));

        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        Assert.Equal(DownloadStage.Validation, report.Stage);
        Assert.Equal(DownloadFailureCategory.Cancelled, report.Failure!.Category);
        Assert.Equal(DownloadStage.Validation, report.Failure.Stage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OutputValidationDoesNotTreatWarningsAsErrorsOrPutCheckTextInStructuredReport(bool failed)
    {
        var report = new OperationReport();
        report.SetStage(DownloadStage.Completed);
        Func<IReadOnlyList<DiagnosticCheck>> checkOutput = () =>
            [new(false, "private-fixture-token-author-text", Warning: !failed)];
        var method = typeof(DiagnosticsRunner).GetMethod("CheckProbeOutput", BindingFlags.Static | BindingFlags.NonPublic)!;

        method.Invoke(null, [report, checkOutput, CancellationToken.None]);

        Assert.Equal(failed ? DownloadStage.Validation : DownloadStage.Completed, report.Stage);
        if (failed) Assert.Equal(DownloadFailureCategory.InvalidOutput, report.Failure!.Category);
        else Assert.Null(report.Failure);
        Assert.DoesNotContain("private-fixture-token-author-text", string.Join('\n', report.ExportLines()));
    }

    private static void AssertValidationSummary(DiagnosticsRunner runner, bool failed)
    {
        var events = runner.ReportLines.Where(line => line.StartsWith("# E2E-REPORT ", StringComparison.Ordinal))
            .Select(line =>
            {
                using var json = JsonDocument.Parse(line[13..]);
                return json.RootElement.Clone();
            }).ToArray();
        var summary = Assert.Single(events, item => item.TryGetProperty("Event", out var kind) && kind.GetString() == "summary");
        Assert.Equal(failed ? "Validation" : "Completed", summary.GetProperty("Stage").GetString());
        if (failed)
        {
            Assert.Equal("InvalidOutput", summary.GetProperty("Failure").GetProperty("Category").GetString());
            Assert.Equal("Validation", summary.GetProperty("Failure").GetProperty("Stage").GetString());
        }
        else Assert.Equal(JsonValueKind.Null, summary.GetProperty("Failure").ValueKind);
        var lastStage = events.Where(item => item.TryGetProperty("Data", out _)).Select(item => item.GetProperty("Data"))
            .Last(item => item.GetProperty("Event").GetString() == "stage");
        Assert.Equal(failed ? "Validation" : "Completed", lastStage.GetProperty("Stage").GetString());
    }

    [Fact]
    public async Task DownloadLogExportUsesIndependentDestinationWhenBookFolderIsUnavailable()
    {
        var books = new CapturingStorage { WriteAccess = Task.FromException<bool>(new InvalidOperationException("Карта недоступна")) };
        var manager = new DownloadManager(new AppSettings(), books, _platform, null, _toasts);
        var runner = new DiagnosticsRunner(new AppSettings(), books, _platform, manager, _toasts, _storage);

        var file = await runner.SaveDownloadLogAsync();

        Assert.NotNull(file);
        Assert.Contains("журнал скачивания", _storage.Text);
        Assert.Contains("# Папка журналов:", _storage.Text);
        Assert.Null(books.Text);
    }

    [Fact]
    public async Task DeniedLogFolderDoesNotSendExportToBookFolder()
    {
        var books = new CapturingStorage();
        _storage.WriteAccess = Task.FromResult(false);
        var manager = new DownloadManager(new AppSettings(), books, _platform, null, _toasts);
        var runner = new DiagnosticsRunner(new AppSettings(), books, _platform, manager, _toasts, _storage);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.SaveDownloadLogAsync());

        Assert.Contains("папке журналов", exception.Message);
        Assert.Null(books.Text);
        Assert.Null(_storage.Text);
    }

    [Fact]
    public void WarningIsIncludedInTheShortReportAndDoesNotBecomeSuccessfulCheck()
    {
        var runner = CreateRunner();

        Invoke(runner, "Warn", "Не получена часть глав: требуется доступ на сайте");

        Assert.Contains(runner.ReportLines, line => line.StartsWith("#   ") && line.Contains("[warn]") && line.Contains("Не получена часть глав"));
        Assert.DoesNotContain(runner.ReportLines, line => line == "# Проблем нет");
        Assert.Equal(1, typeof(DiagnosticsRunner).GetField("_warnings", PrivateInstance)!.GetValue(runner));
        Assert.Equal(0, typeof(DiagnosticsRunner).GetField("_ok", PrivateInstance)!.GetValue(runner));
    }

    [Fact]
    public async Task CancelledAllSitesRunRecordsEveryUnstartedCaseAndSavesReport()
    {
        var runner = CreateRunner();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await InvokeAsync(runner, "RunAsync", cancellation.Token, true);

        Assert.True(runner.IsAllSitesRun);
        Assert.Equal(SiteDiagnosticCatalog.Entries.Count, runner.SiteResults.Count);
        Assert.All(runner.SiteResults, result => Assert.Equal(SiteDiagnosticStatus.Cancelled, result.Status));
        Assert.Contains("Каталог примеров", _storage.Text);
        Assert.DoesNotContain(_toasts.Toasts, toast => toast.Kind == ToastKind.Success);
    }

    [Fact]
    public void SiteTableSurvivesDetailedLogTruncation()
    {
        var runner = CreateRunner();
        typeof(DiagnosticsRunner).GetProperty(nameof(DiagnosticsRunner.IsAllSitesRun))!.SetValue(runner, true);
        var item = new SiteDiagnosticCase("safe-case", "example.test", "https://example.test/book/1", null, null);
        Invoke(runner, "RecordSiteResult", new SiteDiagnosticResult(item, SiteDiagnosticStatus.AccessRestricted, "HTTP 403: доступ ограничен", TimeSpan.FromSeconds(2)));
        for (var index = 0; index < 1000; index++)
            Invoke(runner, "Line", $"Длинная строка {index}: " + new string('Я', 4000));

        Assert.Single(runner.SiteResults);
        Assert.Contains(runner.ReportLines, line => line.StartsWith("# example.test | Вход или ограничение") && line.Contains("safe-case") && line.Contains("HTTP 403"));
    }

    [Fact]
    public void SiteOutcomesDoNotInflateApplicationCountersOrDuplicateSiteFailuresInShortReport()
    {
        var runner = CreateRunner();
        typeof(DiagnosticsRunner).GetProperty(nameof(DiagnosticsRunner.IsAllSitesRun))!.SetValue(runner, true);
        Invoke(runner, "Ok", "Самопроверка формата");
        Invoke(runner, "Warn", "Локальное замечание");
        var item = new SiteDiagnosticCase("case", "example.test", "https://example.test/book/1", null, null);
        Invoke(runner, "RecordSiteResult", new SiteDiagnosticResult(item, SiteDiagnosticStatus.AccessRestricted, "HTTP 403", TimeSpan.Zero));
        Invoke(runner, "RecordSiteResult", new SiteDiagnosticResult(item with { Id = "broken" }, SiteDiagnosticStatus.Error, "Парсер", TimeSpan.Zero));
        for (var index = 0; index < 150; index++) Invoke(runner, "Line", new string('Я', 4000));

        Assert.Equal(1, typeof(DiagnosticsRunner).GetField("_ok", PrivateInstance)!.GetValue(runner));
        Assert.Equal(1, typeof(DiagnosticsRunner).GetField("_warnings", PrivateInstance)!.GetValue(runner));
        Assert.Equal(0, typeof(DiagnosticsRunner).GetField("_failed", PrivateInstance)!.GetValue(runner));
        Assert.Contains(runner.ReportLines, line => line.StartsWith("#   ") && line.Contains("Локальное замечание"));
        Assert.DoesNotContain(runner.ReportLines, line => line.StartsWith("#   ") && line.Contains("example.test"));
        Assert.Contains(runner.ReportLines, line => line.StartsWith("# Итог по сайтам/примерам:") && line.Contains("вход/ограничение 1") && line.Contains("ошибок 1"));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(false, 101)]
    public void AllSitesOptionsAlwaysUseOneChapterAndFreshAnonymousSession(bool images, int chapter)
    {
        var item = new SiteDiagnosticCase("case", "example.test", "https://example.test/book/1", null, null, images, chapter);
        var options = (Elib2Ebook.DomainServices.Configs.Options)typeof(DiagnosticsRunner)
            .GetMethod("CreateSiteProbeOptions", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [item, _root, new AppSettings { Timeout = 240, Images = true, Cover = true, Additional = true, SimpleEpub = true }])!;

        Assert.Null(options.Login);
        Assert.Null(options.Password);
        Assert.Equal("", options.AuthCachePath);
        Assert.Equal("", options.ChapterCachePath);
        Assert.Equal(chapter, options.Start);
        Assert.Equal(chapter, options.End);
        Assert.Equal(60, options.Timeout);
        Assert.Equal(!images, options.NoImage);
        Assert.Equal(!images, options.SimpleEpub);
        Assert.False(options.Cover);
        Assert.False(options.Additional);
        Assert.False(options.AllowAudioDownload);
        Assert.Equal(images ? ["cbz"] : new[] { "fb2", "epub" }, options.Format);
    }

    [Theory]
    [InlineData("booknet.ua", 3, 1, 120)] // 74,5 с в dev.31, из них 30 с ожидания обложки. Теперь обложка может занять 60 с.
    [InlineData("topotoon.ru", 3, 1, 228)]
    [InlineData("inkstory.net", 3, 1, 564)]
    [InlineData("inkstory.net", 2, 1, 250)]
    [InlineData("inkstory.net", 1, 1, 194)]
    [InlineData("inkstory.net", 4, 60, 600)]
    [InlineData("mangalib.me", 3, 1, 132)]
    [InlineData("remanga.org", 3, 1, 576)]
    [InlineData("hentailib.me", 3, 1, 600)] // Количество страниц заранее неизвестно.
    public void FullCheckAllowsForComicPagesAndPacingWithoutChangingRequestLimits(
        string site, int delayMode, double customDelay, int seconds)
    {
        var settings = new AppSettings
        {
            Timeout = 7, ReadIdleTimeoutSeconds = 8,
            DelayMode = delayMode, CustomDelaySeconds = customDelay
        };
        var item = SiteDiagnosticCatalog.Samples.Single(sample => sample.SiteHost == site);
        var probe = DiagnosticsRunner.WithProbeTimeout(item, settings);

        Assert.Equal(TimeSpan.FromSeconds(seconds), probe.Timeout);
        Assert.Equal(1, probe.StartChapter);
        Assert.Equal(TimeSpan.FromMinutes(2), item.Timeout);
        var options = (Elib2Ebook.DomainServices.Configs.Options)typeof(DiagnosticsRunner)
            .GetMethod("CreateSiteProbeOptions", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [probe, _root, settings])!;
        Assert.Equal(7, options.HeadersTimeoutSeconds);
        Assert.Equal(8, options.ReadIdleTimeoutSeconds);
        Assert.Equal(delayMode, options.DelayMode);
        Assert.Equal(customDelay, options.CustomDelaySeconds);
    }

    [Fact]
    public async Task AllSitesLogsTheActualComicBudgetWithoutLimitingPageCount()
    {
        using var fixture = new DiagnosticComicResolverScope();
        var settings = new AppSettings { DelayMode = 3 };
        var downloads = new DownloadManager(settings, _storage, _platform, null, _toasts);
        var runner = new DiagnosticsRunner(settings, _storage, _platform, downloads, _toasts, _storage);
        var item = new SiteDiagnosticCase("comic", "mangalib.me", "https://mangalib.me/ru/manga/valid", null, null, Images: true)
            { EstimatedPages = 9 };
        typeof(DiagnosticsRunner).GetField("_allSiteCases", PrivateInstance)!.SetValue(runner, new[] { item });

        await InvokeAsync(runner, "StepAllSitesAsync", CancellationToken.None);

        var result = Assert.Single(runner.SiteResults);
        Assert.Equal(SiteDiagnosticStatus.Ok, result.Status);
        Assert.Equal(TimeSpan.FromSeconds(228), result.Case.Timeout);
        Assert.Contains(runner.Log, line => line.Contains("общий лимит примера 228 с") && line.Contains("5–10 с"));
        Assert.Contains(runner.Log, line => line.Contains("CBZ: изображений 1"));
    }

    [Theory]
    [InlineData(120, 4, 120, true)]
    [InlineData(120, 4, 60, false)]
    [InlineData(120, 4, 59.99, false)]
    [InlineData(5, 4, 5, false)]
    [InlineData(5, 4, 4.99, false)]
    [InlineData(10, 3, 1, false)]
    [InlineData(11, 3, 120, false)]
    [InlineData(5, 2, 120, false)]
    [InlineData(5, 1, 120, false)]
    public void AllSitesDelayGuardUsesOverallProbeBudgetNotNetworkTimeout(int timeout, int mode, double delay, bool blocked)
    {
        var settings = new AppSettings { Timeout = timeout, DelayMode = mode, CustomDelaySeconds = delay };

        var problem = typeof(DiagnosticsRunner).GetMethod("GetAllSitesSettingsProblem", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [settings]);

        Assert.Equal(blocked, problem != null);
        Assert.Equal(timeout, settings.Timeout);
        Assert.Equal(mode, settings.DelayMode);
        Assert.Equal(delay, settings.CustomDelaySeconds);
    }

    [Fact]
    public void SiteMinimumIsCheckedSeparatelyWithoutBlamingTheNetwork()
    {
        var guard = typeof(DiagnosticsRunner).GetMethod("GetSiteMinimumDelayProblem", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Null(guard.Invoke(null, [new Uri("https://unrelated.example/book"), 5d, 90d]));
        var detail = (string)guard.Invoke(null, [new Uri("https://boovell.ru/story/book"), 120d, 15d]);
        Assert.Contains("15", detail);
        Assert.Contains("короткую диагностику", detail);
        Assert.Null(guard.Invoke(null, [new Uri("https://boovell.ru/story/book"), 5d, 90d]));
    }

    [Fact]
    public async Task IncompatibleAllSitesDelayPreservesPreviousReportAndReleasesReservations()
    {
        var settings = new AppSettings { Timeout = 120, DelayMode = 4, CustomDelaySeconds = 120 };
        var downloads = new DownloadManager(settings, _storage, _platform, null, _toasts);
        var runner = new DiagnosticsRunner(settings, _storage, _platform, downloads, _toasts, _storage);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        // Готовый предыдущий отчёт без обращения к сети.
        await InvokeAsync(runner, "RunAsync", cancelled.Token, true);
        var previousReport = runner.ReportLines.ToArray();
        var previousResult = runner.Result;
        var previousStatus = runner.Status;
        var savedReport = _storage.Text;
        var path = Path.Combine(FileSystem.AppDataDirectory, "logs", "diagnostics-last.log");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "Предыдущая диагностика на диске");

        // Повторное нажатие тоже должно быть отклонено без фонового задания.
        await runner.StartAllSitesAsync();
        await runner.StartAllSitesAsync();

        Assert.False(runner.IsRunning);
        Assert.False(downloads.IsBusy);
        Assert.Equal(0, _platform.NotificationPermissionRequests);
        Assert.Equal(previousReport, runner.ReportLines);
        Assert.Same(previousResult, runner.Result);
        Assert.Equal(previousStatus, runner.Status);
        Assert.Equal(savedReport, _storage.Text);
        Assert.Equal("Предыдущая диагностика на диске", await File.ReadAllTextAsync(path));
        Assert.Equal(120, settings.CustomDelaySeconds);
        Assert.True(downloads.TryReserveDiagnostics(out var lease));
        lease.Dispose();
        Assert.Contains(_toasts.Toasts, toast => toast.Kind == ToastKind.Error &&
            toast.Text.Contains("Проверка всех сайтов не запущена") && toast.Text.Contains("положение 2"));
    }

    [Fact]
    public async Task DelayChangedDuringAllSitesRunSkipsNextProbeBeforeCallingGetter()
    {
        using var fixture = RateLimitFixture.Use();
        var settings = new AppSettings { DelayMode = 2 };
        var downloads = new DownloadManager(settings, _storage, _platform, null, _toasts);
        var runner = new DiagnosticsRunner(settings, _storage, _platform, downloads, _toasts, _storage);
        var first = new SiteDiagnosticCase("first", "ratelimit.test", RateLimitFixture.Site + "/first", null, null);
        var firstOutcome = await (Task<SiteProbeOutcome>)Invoke(runner, "RunSiteProbeAsync", first, CancellationToken.None);
        Assert.Equal(SiteDiagnosticStatus.Ok, firstOutcome.Status);
        Assert.Single(RateLimitFixture.Requests);
        settings.DelayMode = 4;
        settings.CustomDelaySeconds = 120;

        var second = first with { Id = "second", BookUrl = RateLimitFixture.Site + "/second" };
        var secondOutcome = await (Task<SiteProbeOutcome>)Invoke(runner, "RunSiteProbeAsync", second, CancellationToken.None);

        Assert.Equal(SiteDiagnosticStatus.Skipped, secondOutcome.Status);
        Assert.Contains("настроек приложения", secondOutcome.Detail);
        Assert.Contains("положение 2", secondOutcome.Detail);
        Assert.Single(RateLimitFixture.Requests);
        settings.DelayMode = 2;
        var thirdOutcome = await (Task<SiteProbeOutcome>)Invoke(runner, "RunSiteProbeAsync", second, CancellationToken.None);
        Assert.Equal(SiteDiagnosticStatus.Ok, thirdOutcome.Status);
        Assert.Equal(2, RateLimitFixture.Requests.Count);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(503)]
    public void AcceptedTlsWithDeniedHttpAccessIsReportedAsWarning(int status)
    {
        var runner = CreateRunner();
        var probe = new TlsProbeResult { Ok = true, HttpStatusCode = status };
        probe.Lines.Add($"[warn] TLS прошёл; HTTP {status}");
        var report = typeof(DiagnosticsRunner).GetMethod("Report", PrivateInstance, null, [typeof(TlsProbeResult)], null)!;

        report.Invoke(runner, [probe]);

        Assert.Equal(1, typeof(DiagnosticsRunner).GetField("_warnings", PrivateInstance)!.GetValue(runner));
        Assert.Equal(0, typeof(DiagnosticsRunner).GetField("_ok", PrivateInstance)!.GetValue(runner));
        Assert.Contains(runner.ReportLines, line => line.StartsWith("#   ") && line.Contains($"HTTP {status}"));
    }

    [Fact]
    public void AlternativeTlsResponseIsVisibleInShortReportWithoutHidingDefaultFailure()
    {
        var runner = CreateRunner();
        var probe = new TlsProbeResult { Tls12HttpStatusCode = 200 };
        probe.Lines.Add("[FAIL] example.test: штатное TLS-соединение оборвано");
        var report = typeof(DiagnosticsRunner).GetMethod("Report", PrivateInstance, null, [typeof(TlsProbeResult)], null)!;

        report.Invoke(runner, [probe]);

        Assert.Equal(1, typeof(DiagnosticsRunner).GetField("_failed", PrivateInstance)!.GetValue(runner));
        Assert.Equal(0, typeof(DiagnosticsRunner).GetField("_ok", PrivateInstance)!.GetValue(runner));
        Assert.Contains(runner.ReportLines, line => line.StartsWith("#   ") && line.Contains("[FAIL]") && line.Contains("TLS 1.2: HTTP 200"));
    }

    [Fact]
    public void DiagnosticLogStripsEmbeddedPayloadAndKeepsRecentLinesWithinMemoryLimit()
    {
        var runner = CreateRunner();
        Invoke(runner, "Line", "Картинка data:image/png;base64," + new string('A', 5_000_000));

        var first = Assert.Single(runner.Log);
        Assert.DoesNotContain("AAAA", first);
        Assert.True(first.Length < 2500);

        for (var index = 0; index < 1000; index++)
            Invoke(runner, "Line", $"Строка {index}: " + new string('Я', 4000));
        Invoke(runner, "Line", "Последняя диагностическая запись");

        Assert.True(runner.Log.Sum(line => line.Length) < 1_000_000);
        Assert.Contains("Последняя диагностическая запись", runner.Log.Last());
        Assert.DoesNotContain(runner.Log, line => line.Contains("AAAA"));
        Assert.Contains(runner.ReportLines, line => line.StartsWith('#') && line.Contains("огранич", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task HistoryIncludesFailedStartupAndPreviousDownloadWithoutChangingTheirFiles()
    {
        var logs = Path.Combine(FileSystem.AppDataDirectory, "logs");
        Directory.CreateDirectory(logs);
        var downloadPath = Path.Combine(logs, "download.log");
        const string downloadText = "Ранее скачивание завершилось HTTP 403\n";
        await File.WriteAllTextAsync(downloadPath, downloadText);
        await File.WriteAllTextAsync(Path.Combine(logs, "startup.log"), "Прошлый запуск: WebView не открылся\n");
        StartupLog.Begin(logs);
        StartupLog.MarkReady();
        var failedPath = Path.Combine(logs, "startup-failed.log");
        var previousFailure = await File.ReadAllTextAsync(failedPath);
        var runner = CreateRunner();

        await InvokeAsync(runner, "StepHistoryAsync", CancellationToken.None);

        Assert.Contains(runner.ReportLines, line => line.Contains("WebView не открылся"));
        Assert.Contains(runner.ReportLines, line => line.Contains("Ранее скачивание завершилось HTTP 403"));
        Assert.Equal(downloadText, await File.ReadAllTextAsync(downloadPath));
        Assert.Equal(previousFailure, await File.ReadAllTextAsync(failedPath));
        Assert.Null(runner.Result);
        Assert.Null(_storage.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoryRecoversOnlyAnUnfinishedDiagnostic(bool finished)
    {
        var runner = CreateRunner();
        IReadOnlyList<string> previous = finished
            ? ["# Начало", "Сетевой шаг прошлой диагностики", "# Конец: 2026-11-12"]
            : ["# Начало", "Сетевой шаг прошлой диагностики"];
        typeof(DiagnosticsRunner).GetField("_previousDiagnostic", PrivateInstance)!.SetValue(runner, previous);

        await InvokeAsync(runner, "StepHistoryAsync", CancellationToken.None);

        Assert.Equal(!finished, runner.ReportLines.Any(line => line.Contains("Сетевой шаг прошлой диагностики")));
        Assert.Equal(!finished, runner.ReportLines.Any(line => line.StartsWith("#   ") && line.Contains("прошлая диагностика прервалась")));
    }

    private DiagnosticsRunner CreateRunner()
    {
        var settings = new AppSettings();
        var downloads = new DownloadManager(settings, _storage, _platform, null, _toasts);
        return new DiagnosticsRunner(settings, _storage, _platform, downloads, _toasts, _storage);
    }

    [Fact]
    public async Task ExportOfOldDownloadLogRemovesCredentials()
    {
        var logs = Path.Combine(FileSystem.AppDataDirectory, "logs");
        Directory.CreateDirectory(logs);
        await File.WriteAllTextAsync(Path.Combine(logs, "download.log"),
            "HTTP 403 https://example.test/book?%73%49%64=sample-secret&chapter=101\nAuthorization: Bearer old-secret\n");

        await CreateRunner().SaveDownloadLogAsync();

        Assert.DoesNotContain("sample-secret", _storage.Text);
        Assert.DoesNotContain("old-secret", _storage.Text);
        Assert.Contains("HTTP 403", _storage.Text);
        Assert.Contains("chapter=101", _storage.Text);
    }

    [Fact]
    public void ClearRemovesOnlyInternalLogsAndRejectsLateCancelledJobMessages()
    {
        var logs = Path.Combine(FileSystem.AppDataDirectory, "logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(logs, "startup.log"), "Старый сбой запуска");
        StartupLog.Begin(logs);
        StartupLog.MarkReady();
        File.WriteAllText(Path.Combine(logs, "diagnostics-last.log"), "Старая диагностика");
        File.WriteAllText(Path.Combine(logs, "download-events.jsonl"), "Старые события скачивания");
        File.WriteAllText(Path.Combine(logs, "diagnostics-events.jsonl"), "Старые события диагностики");
        var book = Path.Combine(FileSystem.AppDataDirectory, "book.fb2");
        var history = Path.Combine(FileSystem.AppDataDirectory, "history.json");
        var exported = Path.Combine(logs, "E2E-diagnostics-exported.txt");
        foreach (var path in new[] { book, history, exported }) File.WriteAllText(path, "Сохранённые данные");
        var settings = new AppSettings();
        var downloads = new DownloadManager(settings, _storage, _platform, null, _toasts);
        var runner = new DiagnosticsRunner(settings, _storage, _platform, downloads, _toasts, _storage);
        var job = typeof(DownloadManager).GetField("_job", PrivateInstance)!.GetValue(downloads);
        var append = typeof(DownloadManager).GetMethod("AppendLog", PrivateInstance)!;
        append.Invoke(downloads, [job, "Старый журнал скачивания"]);
        Invoke(runner, "Warn", "Старая диагностика в памяти");

        Assert.True(runner.TryClearLogs(out var error), error);
        append.Invoke(downloads, [job, "Запоздалая строка отменённого задания"]);

        Assert.Empty(downloads.Log);
        Assert.Empty(runner.Log);
        Assert.Empty(StartupLog.FailedLines());
        Assert.Null(runner.Summary);
        Assert.Null(runner.Result);
        foreach (var name in new[] { "download.log", "diagnostics-last.log", "startup.log", "startup-failed.log", "download-events.jsonl", "diagnostics-events.jsonl" })
            Assert.False(File.Exists(Path.Combine(logs, name)));
        foreach (var path in new[] { book, history, exported }) Assert.Equal("Сохранённые данные", File.ReadAllText(path));
        Assert.True(runner.TryClearLogs(out error), error);
    }

    [Fact]
    public async Task ClearIsBlockedWhileDownloadWaitsForPermission()
    {
        var permission = new TaskCompletionSource<bool>();
        _storage.WriteAccess = permission.Task;
        var settings = new AppSettings();
        var downloads = new DownloadManager(settings, _storage, _platform, null, _toasts);
        var runner = new DiagnosticsRunner(settings, _storage, _platform, downloads, _toasts, _storage);
        var starting = downloads.StartAsync(new DownloadRequest { Urls = ["https://example.test/book/1"] });
        try
        {
            Assert.True(downloads.IsBusy);
            Assert.False(downloads.IsRunning);
            Assert.False(runner.CanClearLogs);
            Assert.False(runner.TryClearLogs(out var error));
            Assert.NotNull(error);
        }
        finally { permission.SetResult(false); }
        Assert.False(await starting);
        Assert.True(runner.CanClearLogs);
    }

    [Fact]
    public async Task DiagnosticReservationBlocksDownloadWhilePermissionDialogIsPendingAndReleasesOnDenial()
    {
        var permission = new TaskCompletionSource<bool>();
        _storage.WriteAccess = permission.Task;
        var settings = new AppSettings();
        var downloads = new DownloadManager(settings, _storage, _platform, null, _toasts);
        var runner = new DiagnosticsRunner(settings, _storage, _platform, downloads, _toasts, _storage);
        var starting = runner.StartAllSitesAsync();
        Task<bool> ordinary = null;
        try
        {
            Assert.True(runner.IsRunning);
            Assert.True(downloads.IsBusy);
            ordinary = downloads.StartAsync(new DownloadRequest { Urls = ["https://example.test/book/1"] });
            Assert.True(ordinary.IsCompleted, "Обычное скачивание должно быть отклонено до ожидания разрешений");
            Assert.False(await ordinary);
            Assert.False(runner.CanClearLogs);
        }
        finally
        {
            permission.TrySetResult(false);
            await starting;
            if (ordinary != null) await ordinary;
        }
        Assert.False(runner.IsRunning);
        Assert.False(downloads.IsBusy);
        Assert.True(downloads.TryReserveDiagnostics(out var lease));
        lease.Dispose();
        Assert.True(runner.CanClearLogs);
    }

    [Fact]
    public void ClearRechecksDiagnosticActivityWithoutDiscardingItsLog()
    {
        var runner = CreateRunner();
        Invoke(runner, "Line", "Текущий сценарий");
        Assert.True(runner.CanClearLogs);
        // Сценарий успел стартовать после проверки состояния кнопкой.
        typeof(DiagnosticsRunner).GetField("_busy", PrivateInstance)!.SetValue(runner, 1);
        Assert.False(runner.TryClearLogs(out _));
        Assert.False(runner.CanClearLogs);
        Assert.NotEmpty(runner.Log);
    }

    // Проверяем настоящий сценарий без добавления тестовых переключателей в приложение.
    private static object Invoke(DiagnosticsRunner runner, string method, params object[] arguments)
        => typeof(DiagnosticsRunner).GetMethod(method, PrivateInstance)!.Invoke(runner, arguments)!;

    private static Task InvokeAsync(DiagnosticsRunner runner, string method, params object[] arguments)
        => (Task)Invoke(runner, method, arguments);

    public void Dispose()
    {
        StartupLog.MarkReady();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed class FakePreferences : IPreferences
    {
        private readonly Dictionary<string, object> _values = [];
        public T Get<T>(string key, T defaultValue, string sharedName = null)
            => _values.TryGetValue(key, out var value) ? (T)value : defaultValue;
        public void Set<T>(string key, T value, string sharedName = null) => _values[key] = value;
    }

    private sealed class CapturingStorage : ILogStorage
    {
        public string DestinationLabel { get; set; } = "Тестовая папка";
        public string Text { get; private set; }
        public int SaveCalls { get; private set; }
        public string LastSourceDir { get; private set; }
        public Exception SaveError { get; set; }
        public bool CancellationWasRequested { get; private set; }
        public Task<bool> WriteAccess { get; set; } = Task.FromResult(true);

        public async Task<IReadOnlyList<SavedFile>> SaveTreeAsync(string sourceDir, Func<SavedFile, SavedFile> decorate,
            CancellationToken cancellationToken = default, IProgress<StorageProgress> progress = null)
        {
            SaveCalls++;
            LastSourceDir = sourceDir;
            CancellationWasRequested = cancellationToken.IsCancellationRequested;
            cancellationToken.ThrowIfCancellationRequested();
            if (SaveError != null) throw SaveError;
            var path = Assert.Single(Directory.EnumerateFiles(sourceDir, "*.txt", SearchOption.AllDirectories));
            Text = await File.ReadAllTextAsync(path, cancellationToken);
            return [decorate(new SavedFile { Name = Path.GetFileName(path), Uri = "content://test/report", Size = new FileInfo(path).Length,
                Folder = Path.GetDirectoryName(Path.GetRelativePath(sourceDir, path))?.Replace('\\', '/') ?? string.Empty })];
        }

        public Task<bool> EnsureWriteAccessAsync() => WriteAccess;
        public Task<bool> PickFolderAsync() => Task.FromResult(false);
        public void ResetFolder() { }
        public bool Exists(SavedFile file) => true;
        public bool Delete(SavedFile file) => true;
        public bool Open(SavedFile file) => true;
        public void Share(IReadOnlyCollection<SavedFile> files) { }
    }

    private sealed class FakePlatform : IPlatformServices
    {
        public string AppVersion => "0.2.1-dev.test";
        public string BuildNumber => "123";
        public bool IsInForeground => true;
        public bool SupportsDynamicColor => false;
        public bool IsBackgroundWorkRunning => true;
        public bool IsIgnoringBatteryOptimizations => true;
        public int NotificationPermissionRequests { get; private set; }
        public Task RequestNotificationPermissionAsync() { NotificationPermissionRequests++; return Task.CompletedTask; }
        public void StartBackgroundWork(string text) { }
        public void UpdateBackgroundWork(string text) { }
        public void StopBackgroundWork() { }
        public void NotifyFinished(string title, string text) { }
        public void ApplyTheme(bool dark, string background) { }
        public IReadOnlyDictionary<string, string> GetDynamicColorScheme(bool dark) => null;
        public string SaveThumbnail(byte[] image, string path) => null;
        public IReadOnlyList<KeyValuePair<string, string>> DescribeDevice() => [];
        public Task<bool> RequestIgnoreBatteryOptimizationsAsync() => Task.FromResult(true);
    }
}
