using System.IO.Compression;
using System.Text;
using E2E.Droid.Services;

namespace ServiceTests;

public sealed class OwnerDiagnosticsServiceTests : IDisposable
{
    private const string Password = "synthetic-owner-password";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "e2e-owner-trace-tests-" + Guid.NewGuid().ToString("N"));
    private readonly TestStorage _storage = new();
    private OwnerDiagnosticsService Create() => new(_storage, password => password == Password, _root);

    [Fact]
    public async Task WrongPasswordNeverEnablesExportsOrClearsPrivateData()
    {
        using var service = Create();
        await Assert.ThrowsAsync<OwnerDiagnosticsException>(() => service.EnableAsync("wrong"));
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
    public async Task RestartLeavesModeOffButRetainsStoppedCaptureForPasswordGatedExport()
    {
        using (var first = Create())
        {
            await SeedAsync(first);
            Assert.True(first.IsEnabled);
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

        Assert.StartsWith("E2E-PRIVATE-diagnostics-", file.Name);
        Assert.EndsWith(".zip", file.Name);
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

    private sealed class TestStorage : ILogStorage
    {
        public string DestinationLabel => "Synthetic log folder";
        public int PermissionCalls, SaveCalls, ShareCalls;
        public byte[] ZipBytes;
        public Exception SaveError;
        public bool BlockCopy;
        public TaskCompletionSource CopyStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> EnsureWriteAccessAsync() { PermissionCalls++; return Task.FromResult(true); }
        public async Task<IReadOnlyList<SavedFile>> SaveTreeAsync(string sourceDir, Func<SavedFile, SavedFile> decorate,
            CancellationToken cancellationToken = default, IProgress<StorageProgress> progress = null)
        {
            SaveCalls++;
            var file = Assert.Single(Directory.GetFiles(sourceDir));
            ZipBytes = await File.ReadAllBytesAsync(file, cancellationToken);
            if (BlockCopy)
            {
                CopyStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            if (SaveError != null) throw SaveError;
            return [decorate(new SavedFile { Name = Path.GetFileName(file), Uri = "content://synthetic/private", Size = ZipBytes.Length })];
        }
        public Task<bool> PickFolderAsync() => Task.FromResult(false);
        public void ResetFolder() { }
        public bool Exists(SavedFile file) => true;
        public bool Delete(SavedFile file) => true;
        public bool Open(SavedFile file) => false;
        public void Share(IReadOnlyCollection<SavedFile> files) => ShareCalls++;
    }
}
