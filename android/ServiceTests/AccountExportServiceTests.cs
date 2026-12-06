using System.Text;
using System.Text.Json;
using E2E.Droid.Services;
using Microsoft.Maui.Storage;

namespace ServiceTests;

public sealed class AccountExportServiceTests : IDisposable
{
    private const string Password = "synthetic-export-password";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "e2e-export-tests-" + Guid.NewGuid().ToString("N"));
    private readonly TestSecure _secure = new();
    private readonly TestPreferences _preferences = new();
    private readonly TestStorage _storage = new();
    private CredentialStore Store => new(_secure, _preferences, new ToastService());
    private AccountExportService Service => new(Store, _storage, value => value == Password, () => _directory);

    [Fact]
    public async Task SnapshotIncludesAllSiteAccountsAndLegacyButNoUnrelatedSecrets()
    {
        var store = Store;
        var manual = await store.SaveAccountAsync("example.com", new("manual-login", "synthetic-password"));
        await store.SaveAccountAsync("example.com", new(null, null, new("browser-cookie", "synthetic-session")), "Web");
        await store.SetActiveAsync("example.com", manual.Id);
        var typed = await store.SaveAccountAsync("other.example", new(null, null, new("litres", "synthetic-access", "refresh")), "Typed");
        await store.SetActiveAsync("other.example", null);
        _preferences.Value += "\nlegacy.example";
        _secure.Values["cred:legacy.example"] = JsonSerializer.Serialize(new SiteCredential("legacy", "synthetic-legacy"));
        _secure.Values["unrelated-secret"] = "must-not-be-exported";
        _secure.ReadKeys.Clear();
        var snapshot = await store.CaptureForExportAsync();
        Assert.Equal(3, snapshot.Sites.Length);
        Assert.Equal(manual.Id, snapshot.Sites.Single(s => s.Host == "example.com").ActiveAccountId);
        var inactive = snapshot.Sites.Single(s => s.Host == "other.example");
        Assert.Null(inactive.ActiveAccountId); Assert.False(Assert.Single(inactive.Accounts).IsActive);
        Assert.Equal(typed.Credential.Session, inactive.Accounts[0].Credential.Session);
        Assert.Equal("legacy", Assert.Single(snapshot.Sites.Single(s => s.Host == "legacy.example").Accounts).Id);
        Assert.All(_secure.ReadKeys, key => Assert.True(key.StartsWith("cred:") || key.StartsWith("cred-accounts:v1:")));
        Assert.DoesNotContain("must-not-be-exported", JsonSerializer.Serialize(snapshot));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneUnreadableHostAbortsWholeExportWithoutPartialFileOrErrorSecrets(bool storageError)
    {
        await Seed();
        _preferences.Value += "\nbroken.example";
        if (storageError) _secure.FailingKey = "cred-accounts:v1:broken.example";
        else _secure.Values["cred-accounts:v1:broken.example"] = "{malformed-secret";
        var error = await Assert.ThrowsAsync<AccountExportException>(() => Service.ExportAsync(Password));
        Assert.DoesNotContain("secret", error.ToString()); Assert.Null(error.InnerException);
        Assert.Equal(0, _storage.SaveCalls); Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public async Task WrongGateOrDeniedStorageNeverReadsAccounts()
    {
        var error = await Assert.ThrowsAsync<AccountExportException>(() => Service.ExportAsync("wrong"));
        Assert.Equal("Неверный пароль экспорта.", error.Message);
        Assert.Equal(0, _storage.PermissionCalls); Assert.Empty(_secure.ReadKeys);
        _storage.Permission = Task.FromResult(false);
        await Assert.ThrowsAsync<AccountExportException>(() => Service.ExportAsync(Password));
        Assert.Empty(_secure.ReadKeys); Assert.Equal(0, _storage.SaveCalls);
    }

    [Fact]
    public async Task ExportWritesOnlyEncryptedFileToLogStorageAndCleansTemporaryFile()
    {
        await Seed();
        var file = await Service.ExportAsync(Password);
        Assert.EndsWith(".e2eaccounts", file.Name); Assert.Equal("application/octet-stream", file.Mime);
        Assert.False(file.IsBook); Assert.Equal(0, _storage.ShareCalls);
        Assert.Single(_storage.Paths);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_directory));
        Assert.DoesNotContain("synthetic-password", Encoding.UTF8.GetString(_storage.Ciphertext));
        var snapshot = AccountExportFile.Decrypt(_storage.Ciphertext, Password);
        Assert.Equal("synthetic-password", Assert.Single(Assert.Single(snapshot.Sites).Accounts).Credential.Password);
    }

    [Fact]
    public async Task SaveFailureCleansOnlyThisExportAndDoesNotLeakExceptionDetails()
    {
        await Seed();
        Directory.CreateDirectory(_directory);
        var unrelated = Path.Combine(_directory, "unrelated.txt"); await File.WriteAllTextAsync(unrelated, "keep");
        _storage.SaveError = new IOException("synthetic-password in platform error");
        var error = await Assert.ThrowsAsync<AccountExportException>(() => Service.ExportAsync(Password));
        Assert.DoesNotContain("synthetic-password", error.ToString()); Assert.Null(error.InnerException);
        Assert.Equal([unrelated], Directory.EnumerateFileSystemEntries(_directory).ToArray());
    }

    [Fact]
    public async Task RepeatedClickIsRejectedAndCancellationBeforeCaptureCreatesNothing()
    {
        var permission = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _storage.Permission = permission.Task;
        using var ct = new CancellationTokenSource(); var service = Service;
        var first = service.ExportAsync(Password, ct.Token);
        await _storage.PermissionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<AccountExportException>(() => service.ExportAsync(Password));
        Assert.Contains("уже выполняется", error.Message);
        ct.Cancel(); permission.SetResult(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Empty(_secure.ReadKeys); Assert.Equal(0, _storage.SaveCalls); Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public async Task CancellationWhileCopyingCleansEncryptedTemporaryFiles()
    {
        await Seed(); _storage.BlockCopy = true;
        using var ct = new CancellationTokenSource();
        var export = Service.ExportAsync(Password, ct.Token);
        await _storage.CopyStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        ct.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => export);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_directory)); Assert.Equal(0, _storage.ShareCalls);
    }

    private async Task Seed() => Assert.NotNull(await Store.SaveAccountAsync("example.com", new("synthetic-login", "synthetic-password")));
    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    private sealed class TestSecure : ISecureStorage
    {
        public Dictionary<string, string> Values = [];
        public List<string> ReadKeys = [];
        public string FailingKey;
        public Task<string> GetAsync(string key)
        {
            ReadKeys.Add(key);
            return key == FailingKey ? Task.FromException<string>(new IOException("secret-token")) : Task.FromResult(Values.GetValueOrDefault(key));
        }
        public Task SetAsync(string key, string value) { Values[key] = value; return Task.CompletedTask; }
        public bool Remove(string key) => Values.Remove(key);
    }
    private sealed class TestPreferences : IPreferences
    {
        public string Value = "";
        public T Get<T>(string key, T defaultValue, string sharedName = null) => (T)(object)Value;
        public void Set<T>(string key, T value, string sharedName = null) => Value = (string)(object)value;
    }
    private sealed class TestStorage : ILogStorage
    {
        public string DestinationLabel => "Synthetic log folder";
        public Task<bool> Permission = Task.FromResult(true);
        public TaskCompletionSource PermissionStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CopyStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int PermissionCalls, SaveCalls, ShareCalls;
        public bool BlockCopy;
        public Exception SaveError;
        public List<string> Paths = [];
        public byte[] Ciphertext;
        public Task<bool> EnsureWriteAccessAsync() { PermissionCalls++; PermissionStarted.TrySetResult(); return Permission; }
        public async Task<IReadOnlyList<SavedFile>> SaveTreeAsync(string sourceDir, Func<SavedFile, SavedFile> decorate,
            CancellationToken cancellationToken = default, IProgress<StorageProgress> progress = null)
        {
            SaveCalls++;
            var file = Assert.Single(Directory.GetFiles(sourceDir)); Paths.Add(file);
            Assert.EndsWith(".e2eaccounts", file);
            Ciphertext = await File.ReadAllBytesAsync(file, cancellationToken);
            CopyStarted.TrySetResult();
            if (BlockCopy) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (SaveError != null) throw SaveError;
            return [decorate(new SavedFile { Name = Path.GetFileName(file), Uri = "content://synthetic/file", Size = Ciphertext.Length })];
        }
        public Task<bool> PickFolderAsync() => Task.FromResult(false);
        public void ResetFolder() { }
        public bool Exists(SavedFile file) => true;
        public bool Delete(SavedFile file) => true;
        public bool Open(SavedFile file) => false;
        public void Share(IReadOnlyCollection<SavedFile> files) => ShareCalls++;
    }
}
