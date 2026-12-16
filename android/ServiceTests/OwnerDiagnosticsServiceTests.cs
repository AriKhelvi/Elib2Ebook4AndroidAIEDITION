using System.IO.Compression;
using System.Text;
using System.Reflection;
using E2E.Droid.Services;

namespace ServiceTests;

public sealed class OwnerDiagnosticsServiceTests : IDisposable
{
    private const string Password = "synthetic-owner-password";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "e2e-owner-trace-tests-" + Guid.NewGuid().ToString("N"));
    private readonly TestStorage _storage = new();
    private readonly TestPreferences _preferences = new();
    private OwnerDiagnosticsService Create(string version = "test") => new(_storage, password => password == Password,
        _root, new ForegroundPlatform { AppVersion = version }, preferences: _preferences);

    [Fact]
    public async Task ExistingLogsFromOlderVersionsDoNotEnableRecording()
    {
        using (var service = new OwnerDiagnosticsService(_storage, password => password == Password, _root))
        {
            await service.AutoSaveAsync(["must-not-be-recorded"]);
            Assert.False(Directory.Exists(_root));
            await SeedAsync(service);
        }
        using var restarted = Create();
        Assert.True(restarted.HasCapture);
        Assert.False(restarted.IsEnabled);
        await restarted.AutoSaveAsync(["must-not-be-exported"]);
        Assert.Equal(0, _storage.SaveCalls);
        Assert.Equal(0, _storage.PermissionCalls);
    }

    [Theory]
    [InlineData("0.3.1")]
    [InlineData("0.3.2")]
    public async Task RestartOrUpdateResumesInANewSessionWithoutSavingPassword(string version)
    {
        string previous;
        using (var first = Create("0.3.1"))
            previous = await SeedAsync(first);
        Assert.True(Assert.IsType<bool>(Assert.Single(_preferences.Values).Value));

        using var restored = Create(version);
        Assert.True(restored.IsEnabled);
        Assert.Null(restored.ModeWarning);
        Assert.NotEqual(previous, restored.Capture.DirectoryPath);
        Assert.Equal(0, _storage.SaveCalls);
        restored.Capture.Write("test", "new-session-only");
        await restored.AutoSaveAsync();
        var text = ArchiveText(Assert.Single(_storage.SavedArchives));
        Assert.Contains("new-session-only", text);
        Assert.Contains("E2E " + version, text);
        Assert.DoesNotContain("synthetic-token", text);
        Assert.DoesNotContain(Password, text);
        Assert.True(File.Exists(Path.Combine(previous, "payload.bin")));
    }

    [Fact]
    public async Task ManualDisableStaysOffOnUpdateEvenWhenFinalSnapshotFails()
    {
        using (var first = Create())
        {
            await SeedAsync(first);
            _storage.SaveError = new IOException();
            await first.DisableAsync();
            Assert.NotNull(first.LastAutoSaveError);
        }
        using var updated = Create("next");
        Assert.False(updated.IsEnabled);
        Assert.True(updated.HasCapture);
        await Assert.ThrowsAsync<OwnerDiagnosticsException>(() => updated.ExportAsync("wrong"));
    }

    [Fact]
    public async Task RestoreFailureDoesNotBreakStartupAndCanBeTurnedOff()
    {
        using (var first = Create()) await first.EnableAsync(Password);
        var blocked = Path.Combine(_root, "not-a-directory");
        await File.WriteAllTextAsync(blocked, "");
        using var updated = new OwnerDiagnosticsService(_storage, _ => false, blocked, preferences: _preferences);
        Assert.False(updated.IsEnabled);
        Assert.NotNull(updated.ModeWarning);
        updated.Disable();
        Assert.Null(updated.ModeWarning);
        using var next = Create();
        Assert.False(next.IsEnabled);
    }

    [Fact]
    public async Task SettingWriteFailureStopsRecordingAndAllowsRetry()
    {
        using var service = Create();
        await service.EnableAsync(Password);
        _preferences.FailWrites = true;
        service.Disable();
        Assert.False(service.IsEnabled);
        Assert.NotNull(service.ModeWarning);
        _preferences.FailWrites = false;
        service.Disable();
        Assert.Null(service.ModeWarning);
        using var next = Create();
        Assert.False(next.IsEnabled);
    }

    [Fact]
    public async Task EveryAutoSavePreservesCurrentSessionAsTextAndZipWithoutDisablingOrExportingOlderSessions()
    {
        using var service = Create();
        await SeedAsync(service);
        service.Capture.Write("test", "old-session-only");
        service.Disable();
        var current = await SeedAsync(service);
        service.Capture.Write("test", "first-operation");

        await service.AutoSaveAsync(["first-operation-summary"]);
        service.Capture.Write("test", "second-operation");
        await service.AutoSaveAsync(["second-operation-summary"]);

        Assert.True(service.IsEnabled);
        Assert.Equal(2, _storage.SavedArchives.Count);
        Assert.Equal(2, _storage.SavedTexts.Count);
        Assert.Equal(4, _storage.SavedNames.Distinct().Count());
        Assert.DoesNotContain("old-session-only", ArchiveText(_storage.SavedArchives[0]));
        Assert.DoesNotContain("second-operation", ArchiveText(_storage.SavedArchives[0]));
        Assert.Contains("first-operation", ArchiveText(_storage.SavedArchives[1]));
        Assert.Contains("second-operation", ArchiveText(_storage.SavedArchives[1]));
        Assert.Contains("synthetic-token", _storage.SavedTexts[0]);
        Assert.Contains("second-operation-summary", _storage.SavedTexts[1]);
        Assert.NotNull(service.LastAutoSavedArchive);
        Assert.Null(service.LastAutoSaveError);
        Assert.True(File.Exists(Path.Combine(current, "payload.bin")));
        Assert.Equal(0, _storage.ShareCalls);
    }

    [Fact]
    public async Task ActiveSnapshotUsesFixedLengthsAndLaterSnapshotIncludesLateWrites()
    {
        using var service = Create();
        await SeedAsync(service);
        _storage.BeforePermission = () => service.Capture.Write("test", "late-after-snapshot");
        await service.AutoSaveAsync();
        Assert.DoesNotContain("late-after-snapshot", ArchiveText(_storage.ZipBytes));
        Assert.DoesNotContain("late-after-snapshot", _storage.SavedTexts[0]);
        Assert.Contains("partial", ArchiveText(_storage.ZipBytes));
        _storage.BeforePermission = null;
        await service.AutoSaveAsync();
        Assert.Contains("late-after-snapshot", ArchiveText(_storage.ZipBytes));
    }

    [Fact]
    public async Task AutoSaveFailureKeepsLocalReportsAndModeForRetryWithoutLeakingProviderError()
    {
        using var service = Create();
        var capture = await SeedAsync(service);
        _storage.SaveError = new IOException("synthetic-secret-provider-message");
        await service.AutoSaveAsync(["retained-summary"]);
        Assert.True(service.IsEnabled);
        Assert.Null(service.LastAutoSavedArchive);
        Assert.DoesNotContain("synthetic-secret", service.LastAutoSaveError);
        Assert.Contains("retained-summary", await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(capture, "report-*.txt"))));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_root, "exports")));
        _storage.SaveError = null;
        await service.AutoSaveAsync();
        Assert.Null(service.LastAutoSaveError);
        Assert.Contains("retained-summary", ArchiveText(_storage.ZipBytes));
    }

    [Fact]
    public async Task LowSpaceStopsAutoExportWithoutDeletingOriginalsOrThrowing()
    {
        using var service = new OwnerDiagnosticsService(_storage, password => password == Password, _root,
            new RateLimitFixture.Platform(), availableBytes: () => 256L * 1024 * 1024);
        var capture = await SeedAsync(service);
        await service.AutoSaveAsync(["low-space-summary"]);
        Assert.NotNull(service.LastAutoSaveError);
        Assert.Equal(0, _storage.SaveCalls);
        Assert.True(File.Exists(Path.Combine(capture, "payload.bin")));
        Assert.Single(Directory.GetFiles(capture, "report-*.txt"));
    }

    [Fact]
    public async Task DisableAsyncSavesFinalSessionAndStoppedOperationCanStillSaveItsSummary()
    {
        using var service = Create();
        await SeedAsync(service);
        var capture = service.Capture;
        await service.DisableAsync();
        Assert.False(service.IsEnabled);
        Assert.Single(_storage.SavedArchives);
        capture.Write("test", "must-not-be-recorded-after-disable");
        await service.AutoSaveAsync(capture, ["cancelled-operation-summary"]);
        Assert.Equal(2, _storage.SavedArchives.Count);
        Assert.Contains("cancelled-operation-summary", ArchiveText(_storage.ZipBytes));
        Assert.DoesNotContain("must-not-be-recorded-after-disable", ArchiveText(_storage.ZipBytes));
    }

    [Theory]
    [InlineData("success", false)]
    [InlineData("error", false)]
    [InlineData("cancel", false)]
    [InlineData("success", true)]
    public async Task DownloadFinalizationAutoSavesEveryOutcomeAndExportFailureCannotFailTheBook(string outcome, bool exportFails)
    {
        PrepareAppEnvironment();
        using var fixture = RateLimitFixture.Use();
        using var service = Create();
        await service.EnableAsync(Password);
        _storage.SaveError = exportFails ? new IOException("synthetic-export-secret") : null;
        var manager = new DownloadManager(new AppSettings(), new RateLimitFixture.Storage(),
            new RateLimitFixture.Platform(), new HistoryStore(), new ToastService(), ownerDiagnostics: service);
        var jobType = typeof(DownloadManager).GetNestedType("Job", BindingFlags.NonPublic)!;
        var job = Activator.CreateInstance(jobType, new DownloadRequest
        {
            Urls = [RateLimitFixture.Site + (outcome == "error" ? "/forbidden" : "/next")], Formats = ["fb2"]
        })!;
        jobType.GetProperty("FullTrace")!.SetValue(job, service.Capture);
        typeof(DownloadManager).GetField("_job", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(manager, job);
        typeof(DownloadManager).GetProperty(nameof(DownloadManager.State))!.SetValue(manager, DownloadState.Running);
        try
        {
            if (outcome == "cancel") manager.Cancel();
            await ((Task)typeof(DownloadManager).GetMethod("RunAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(manager, [job])!).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(outcome switch { "success" => DownloadState.Done, "error" => DownloadState.Failed, _ => DownloadState.Cancelled }, manager.State);
            Assert.True(service.IsEnabled);
            if (exportFails)
            {
                Assert.NotNull(service.LastAutoSaveError);
                Assert.Single(Directory.GetFiles(service.Capture.DirectoryPath, "report-*.txt"));
                Assert.Single(manager.Saved);
            }
            else
            {
                Assert.Single(_storage.SavedArchives);
                Assert.False(_storage.LastSaveToken.CanBeCanceled);
                Assert.Contains("download-finish", ArchiveText(_storage.ZipBytes));
                Assert.Contains("# Итог:", Assert.Single(_storage.SavedTexts));
            }
        }
        finally { ((CancellationTokenSource)jobType.GetProperty("Cts")!.GetValue(job)!).Dispose(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiagnosticFinalizationAutoSavesAfterCancellationAndKeepsBookFolderReport(bool allSites)
    {
        PrepareAppEnvironment();
        using var service = Create();
        await service.EnableAsync(Password);
        var books = new TestBookStorage();
        var settings = new AppSettings();
        var platform = new RateLimitFixture.Platform();
        var toasts = new ToastService();
        var manager = new DownloadManager(settings, books, platform, new HistoryStore(), toasts, ownerDiagnostics: service);
        var runner = new DiagnosticsRunner(settings, books, platform, manager, toasts, _storage, service);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Changed += () =>
        {
            if (runner.Status == "Запускаю…") runner.Cancel();
            if (!runner.IsRunning) completed.TrySetResult();
        };
        if (allSites) await runner.StartAllSitesAsync(); else await runner.StartAsync();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.NotNull(runner.Result);
        Assert.Equal("diagnostics", runner.Result.Folder);
        Assert.Single(_storage.SavedArchives);
        Assert.False(_storage.LastSaveToken.CanBeCanceled);
        Assert.Contains("Сценарий не завершён", Assert.Single(_storage.SavedTexts));
        Assert.True(service.IsEnabled);
    }

    private void PrepareAppEnvironment()
    {
        FileSystem.CacheDirectory = Path.Combine(_root, "cache");
        FileSystem.AppDataDirectory = Path.Combine(_root, "data");
        Preferences.Default = new RateLimitFixture.Preferences();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadKeepsForegroundContinuouslyUntilPrivateExportCompletes(bool cancel)
    {
        PrepareAppEnvironment();
        using var fixture = RateLimitFixture.Use();
        using var service = Create();
        await service.EnableAsync(Password);
        var releaseCopy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _storage.PauseCopyUntil = releaseCopy.Task;
        var platform = new ForegroundPlatform();
        var manager = new DownloadManager(new AppSettings(), new RateLimitFixture.Storage(), platform,
            new HistoryStore(), new ToastService(), ownerDiagnostics: service);
        if (cancel) manager.Changed += () => { if (manager.IsRunning) manager.Cancel(); };
        try
        {
            Assert.True(await manager.StartAsync(new DownloadRequest { Urls = [RateLimitFixture.Site + "/next"], Formats = ["fb2"] }));
            await _storage.CopyStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(cancel ? DownloadState.Cancelled : DownloadState.Done, manager.State);
            Assert.Equal(1, platform.Starts);
            Assert.Equal(0, platform.Stops);
        }
        finally { releaseCopy.TrySetResult(); }
        await platform.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, platform.Starts);
        Assert.Equal(1, platform.Stops);
    }

    [Fact]
    public async Task WrongPasswordNeverEnablesExportsOrClearsPrivateData()
    {
        using var service = Create();
        await Assert.ThrowsAsync<OwnerDiagnosticsException>(() => service.EnableAsync("wrong"));
        Assert.Empty(_preferences.Values);
        Assert.False(service.IsEnabled);
        Assert.Null(service.Capture);
        Assert.False(Directory.Exists(_root));

        var capture = await SeedAsync(service);
        service.Disable();
        await Assert.ThrowsAsync<OwnerDiagnosticsException>(() => service.ExportAsync("wrong"));
        await Assert.ThrowsAsync<OwnerDiagnosticsException>(() => service.ClearAsync("wrong"));
        Assert.True(File.Exists(Path.Combine(capture, "payload.bin")));
        Assert.Equal(0, _storage.PermissionCalls);
        Assert.Equal(0, _storage.SaveCalls);
    }

    [Fact]
    public async Task RestartAfterExplicitDisableRetainsStoppedCaptureForPasswordGatedExport()
    {
        using (var first = Create())
        {
            await SeedAsync(first);
            Assert.True(first.IsEnabled);
            first.Disable();
        }
        using var restarted = Create();
        Assert.False(restarted.IsEnabled);
        Assert.Null(restarted.Capture);
        Assert.True(restarted.HasCapture);
        await restarted.ExportAsync(Password);
        Assert.Contains("synthetic-token", ArchiveText(_storage.ZipBytes));
    }

    [Fact]
    public async Task RunningCaptureCannotBeExportedOrClearedAndDisablingStopsOldReferences()
    {
        using var service = Create();
        await SeedAsync(service);
        var oldCapture = service.Capture;
        await Assert.ThrowsAsync<OwnerDiagnosticsException>(() => service.ExportAsync(Password));
        await Assert.ThrowsAsync<OwnerDiagnosticsException>(() => service.ClearAsync(Password));
        Assert.Equal(0, _storage.SaveCalls);
        service.Disable();
        oldCapture.Write("late", "must-not-be-recorded-after-disable");
        Assert.False(service.IsEnabled);
        Assert.Null(service.Capture);
        await service.ExportAsync(Password);
        Assert.DoesNotContain("must-not-be-recorded-after-disable", ArchiveText(_storage.ZipBytes));
    }

    [Fact]
    public async Task ExplicitExportPreservesEverySessionAndDoesNotShareOrDeleteSources()
    {
        using var service = Create();
        var first = await SeedAsync(service);
        service.Disable();
        var second = await SeedAsync(service);
        service.Disable();
        Assert.NotEqual(first, second);

        var file = await service.ExportAsync(Password);

        Assert.Matches(@"^E2E4A-test-\d{8}-\d{6}\.zip$", file.Name);
        Assert.Equal("application/zip", file.Mime);
        Assert.Equal(0, _storage.ShareCalls);
        using var archive = new ZipArchive(new MemoryStream(_storage.ZipBytes));
        Assert.Equal(2, archive.Entries.Count(entry => entry.Name == "payload.bin"));
        Assert.Contains(archive.Entries, entry => entry.FullName == "READ-ME-PRIVATE.txt");
        Assert.Contains("НЕ зашифрован", ArchiveText(_storage.ZipBytes));
        Assert.True(File.Exists(Path.Combine(first, "payload.bin")));
        Assert.True(File.Exists(Path.Combine(second, "payload.bin")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "exports")));
    }

    [Fact]
    public async Task SaveFailureAndCancellationCleanStagingButKeepPrivateSourceAndHideErrorSecrets()
    {
        using var service = Create();
        var capture = await SeedAsync(service);
        service.Disable();
        _storage.SaveError = new IOException("synthetic-secret in provider message");
        var error = await Assert.ThrowsAsync<OwnerDiagnosticsException>(() => service.ExportAsync(Password));
        Assert.DoesNotContain("synthetic-secret", error.ToString());
        Assert.Null(error.InnerException);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "exports")));
        Assert.True(File.Exists(Path.Combine(capture, "payload.bin")));

        _storage.SaveError = null;
        _storage.BlockCopy = true;
        using var cancellation = new CancellationTokenSource();
        var export = service.ExportAsync(Password, cancellation.Token);
        await _storage.CopyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<OwnerDiagnosticsException>(() => service.EnableAsync(Password));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => export);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "exports")));
        Assert.True(File.Exists(Path.Combine(capture, "payload.bin")));
    }

    [Fact]
    public async Task ClearRemovesOnlyPrivateCaptureDirectoriesAndKeepsExportedZip()
    {
        using var service = Create();
        var capture = await SeedAsync(service);
        service.Disable();
        await service.ExportAsync(Password);
        var unrelated = Path.Combine(_root, "captures", "capture-not-owned");
        Directory.CreateDirectory(unrelated);
        await File.WriteAllTextAsync(Path.Combine(unrelated, "keep.txt"), "keep");

        await service.ClearAsync(Password);

        Assert.False(Directory.Exists(capture));
        Assert.False(service.HasCapture);
        Assert.True(File.Exists(Path.Combine(unrelated, "keep.txt")));
        Assert.NotEmpty(_storage.ZipBytes);
    }

    [Fact]
    public async Task CancellationBeforeActivationDoesNotCreatePrivateFiles()
    {
        using var service = Create();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.EnableAsync(Password, cancellation.Token));
        Assert.Empty(_preferences.Values);
        Assert.False(service.IsEnabled);
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task DisableDuringPasswordCheckCannotEnableLateOrCreateCapture()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var service = new OwnerDiagnosticsService(_storage, _ =>
        {
            started.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return true;
        }, _root);
        var enable = service.EnableAsync(Password);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            service.Disable();
            release.Set();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enable);
            Assert.False(service.IsEnabled);
            Assert.False(Directory.Exists(_root));
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task GateFailureCannotRevealSecretDetailsOrLeaveModeEnabled()
    {
        using var service = new OwnerDiagnosticsService(_storage,
            _ => throw new InvalidOperationException("synthetic-private-gate-error"), _root);
        var error = await Assert.ThrowsAsync<OwnerDiagnosticsException>(() => service.EnableAsync(Password));
        Assert.DoesNotContain("synthetic-private", error.ToString());
        Assert.False(service.IsEnabled);
        Assert.False(Directory.Exists(_root));
    }

    private static async Task<string> SeedAsync(OwnerDiagnosticsService service)
    {
        await service.EnableAsync(Password);
        var directory = service.Capture.DirectoryPath;
        service.Capture.Write("HTTP", "Authorization: Bearer synthetic-token");
        await File.WriteAllBytesAsync(Path.Combine(directory, "payload.bin"), [0, 1, 2, 255]);
        return directory;
    }

    private static string ArchiveText(byte[] bytes)
    {
        using var archive = new ZipArchive(new MemoryStream(bytes));
        var result = new StringBuilder();
        foreach (var entry in archive.Entries.Where(entry => entry.Name != "payload.bin"))
        {
            using var stream = entry.Open();
            using var reader = new StreamReader(stream);
            result.Append(reader.ReadToEnd());
        }
        return result.ToString();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class TestPreferences : IPreferences
    {
        public readonly Dictionary<string, object> Values = [];
        public bool FailWrites;
        public T Get<T>(string key, T defaultValue, string sharedName = null)
            => Values.TryGetValue(key, out var value) ? (T)value : defaultValue;
        public void Set<T>(string key, T value, string sharedName = null)
        {
            if (FailWrites) throw new IOException();
            Values[key] = value;
        }
    }

    private sealed class TestStorage : ILogStorage
    {
        public string DestinationLabel => "Synthetic log folder";
        public int PermissionCalls, SaveCalls, ShareCalls;
        public byte[] ZipBytes;
        public readonly List<byte[]> SavedArchives = [];
        public readonly List<string> SavedTexts = [];
        public readonly List<string> SavedNames = [];
        public Action BeforePermission;
        public CancellationToken LastSaveToken;
        public Exception SaveError;
        public bool BlockCopy;
        public Task PauseCopyUntil;
        public TaskCompletionSource CopyStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> EnsureWriteAccessAsync() { PermissionCalls++; BeforePermission?.Invoke(); return Task.FromResult(true); }
        public async Task<IReadOnlyList<SavedFile>> SaveTreeAsync(string sourceDir, Func<SavedFile, SavedFile> decorate,
            CancellationToken cancellationToken = default, IProgress<StorageProgress> progress = null)
        {
            SaveCalls++;
            LastSaveToken = cancellationToken;
            var files = Directory.GetFiles(sourceDir);
            ZipBytes = await File.ReadAllBytesAsync(files.Single(file => Path.GetExtension(file) == ".zip"), cancellationToken);
            if (PauseCopyUntil != null)
            {
                CopyStarted.TrySetResult();
                await PauseCopyUntil;
            }
            if (BlockCopy)
            {
                CopyStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            if (SaveError != null) throw SaveError;
            var saved = new List<SavedFile>();
            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                for (var i = 2; SavedNames.Contains(name); i++) name = Path.GetFileNameWithoutExtension(file) + $" ({i})" + Path.GetExtension(file);
                SavedNames.Add(name);
                if (Path.GetExtension(file) == ".zip") SavedArchives.Add(await File.ReadAllBytesAsync(file, cancellationToken));
                else SavedTexts.Add(await File.ReadAllTextAsync(file, cancellationToken));
                saved.Add(decorate(new SavedFile { Name = name, Uri = "content://synthetic/private/" + name, Size = new FileInfo(file).Length }));
            }
            return saved;
        }
        public Task<bool> PickFolderAsync() => Task.FromResult(false);
        public void ResetFolder() { }
        public bool Exists(SavedFile file) => true;
        public bool Delete(SavedFile file) => true;
        public bool Open(SavedFile file) => false;
        public void Share(IReadOnlyCollection<SavedFile> files) => ShareCalls++;
    }

    private sealed class TestBookStorage : IBookStorage
    {
        public string DestinationLabel => "Synthetic book folder";
        public Task<bool> EnsureWriteAccessAsync() => Task.FromResult(true);
        public Task<IReadOnlyList<SavedFile>> SaveTreeAsync(string sourceDir, Func<SavedFile, SavedFile> decorate,
            CancellationToken cancellationToken = default, IProgress<StorageProgress> progress = null)
            => Task.FromResult<IReadOnlyList<SavedFile>>(Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories)
                .Select(file => decorate(new SavedFile { Name = Path.GetFileName(file),
                    Folder = Path.GetDirectoryName(Path.GetRelativePath(sourceDir, file))!, Uri = "content://synthetic/book" })).ToArray());
        public Task<bool> PickFolderAsync() => Task.FromResult(false);
        public void ResetFolder() { }
        public bool Exists(SavedFile file) => true;
        public bool Delete(SavedFile file) => true;
        public bool Open(SavedFile file) => false;
        public void Share(IReadOnlyCollection<SavedFile> files) { }
    }

    private sealed class ForegroundPlatform : IPlatformServices
    {
        public int Starts, Stops;
        public TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string AppVersion { get; init; } = "test";
        public string BuildNumber => "1";
        public bool IsInForeground => true;
        public bool SupportsDynamicColor => false;
        public bool IsBackgroundWorkRunning => Starts > Stops;
        public bool IsIgnoringBatteryOptimizations => true;
        public Task RequestNotificationPermissionAsync() => Task.CompletedTask;
        public void StartBackgroundWork(string text) => Interlocked.Increment(ref Starts);
        public void UpdateBackgroundWork(string text) { }
        public void StopBackgroundWork() { Interlocked.Increment(ref Stops); Stopped.TrySetResult(); }
        public void NotifyFinished(string title, string text) { }
        public void ApplyTheme(bool dark, string background) { }
        public IReadOnlyDictionary<string, string> GetDynamicColorScheme(bool dark) => null;
        public string SaveThumbnail(byte[] image, string path) => null;
        public IReadOnlyList<KeyValuePair<string, string>> DescribeDevice() => [];
        public Task<bool> RequestIgnoreBatteryOptimizationsAsync() => Task.FromResult(true);
    }
}
