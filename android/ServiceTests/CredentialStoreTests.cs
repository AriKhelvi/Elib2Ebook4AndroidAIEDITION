using System.Security.Cryptography;
using E2E.Droid.Services;
using Microsoft.Maui.Storage;

namespace ServiceTests;

public sealed class CredentialStoreTests
{
    private readonly FakeSecureStorage _secure = new();
    private readonly FakePreferences _preferences = new();
    private readonly ToastService _toasts = new();
    private CredentialStore Store() => new(_secure, _preferences, _toasts);

    [Fact]
    public async Task EditingLoginCreatesAnotherAccountAndPreservesHistoryIdentity()
    {
        var store = Store();
        var first = await store.SaveAccountAsync("example.com", new("first", "secret1"), "Первый");
        var changed = await store.SaveAccountAsync("example.com", new("second", "secret2"), "Второй", first.Id);
        Assert.NotEqual(first.Id, changed.Id);
        Assert.Equal("first", (await store.GetAccountAsync("example.com", first.Id)).Credential.Login);
        Assert.Equal(changed.Id, (await store.GetActiveAccountAsync("example.com")).Id);
        Assert.Equal(2, (await store.GetAccountsAsync("example.com")).Count);
    }

    [Fact]
    public async Task SaveAndReadRoundTripAndIndexContainsNoCredentials()
    {
        var store = Store();
        var credential = new SiteCredential("user", "secret");
        Assert.True(await store.SaveAsync("example.com", credential));
        Assert.Equal(credential, await store.GetAsync("example.com"));
        Assert.Equal(["example.com"], store.Hosts);
        Assert.Equal("example.com", _preferences.Value);
        Assert.Empty(_toasts.Toasts);
    }

    [Fact]
    public async Task FailedWriteKeepsExistingIndexAndDoesNotLeakErrorDetails()
    {
        _preferences.Value = "old.example";
        _secure.WriteError = new CryptographicException("secret-password");
        var store = Store();
        Assert.False(await store.SaveAsync("new.example", new SiteCredential("user", "secret-password")));
        Assert.Equal(["old.example"], store.Hosts);
        Assert.DoesNotContain("secret-password", Assert.Single(_toasts.Toasts).Text);
    }

    [Fact]
    public async Task UnavailableKeystoreDoesNotEraseCredentialsAndWarnsOnce()
    {
        _secure.ReadError = new CryptographicException("secret-password");
        _preferences.Value = "example.com";
        var store = Store();
        Assert.Null(await store.GetAsync("example.com"));
        Assert.Null(await store.GetAsync("other.example"));
        Assert.Equal(0, _secure.RemoveCalls);
        Assert.Equal(["example.com"], store.Hosts);
        Assert.DoesNotContain("secret-password", Assert.Single(_toasts.Toasts).Text);
    }

    [Fact]
    public async Task InvalidJsonIsReportedWithoutDeletingOtherEntries()
    {
        _secure.Values["cred:example.com"] = "{broken";
        var store = Store();
        Assert.Null(await store.GetAsync("example.com"));
        Assert.Equal(0, _secure.RemoveCalls);
        Assert.Single(_toasts.Toasts);
    }

    [Fact]
    public async Task MissingEntryIsNotAnError()
    {
        Assert.Null(await Store().GetAsync("example.com"));
        Assert.Empty(_toasts.Toasts);
    }

    [Fact]
    public void FailedRemovalKeepsHostVisibleForRetry()
    {
        _preferences.Value = "example.com";
        _secure.RemoveError = new CryptographicException("secret-password");
        var store = Store();
        Assert.False(store.Remove("example.com"));
        Assert.Equal(["example.com"], store.Hosts);
        Assert.DoesNotContain("secret-password", Assert.Single(_toasts.Toasts).Text);
    }

    [Fact]
    public void MissingKeyCanBeRemovedFromStaleIndex()
    {
        _preferences.Value = "example.com\nother.example";
        var store = Store();
        Assert.True(store.Remove("example.com"));
        Assert.Equal(["other.example"], store.Hosts);
    }

    [Fact]
    public void UnavailablePreferencesDoNotCrashSettings()
    {
        _preferences.Error = new IOException();
        Assert.Empty(Store().Hosts);
        Assert.Single(_toasts.Toasts);
    }

    [Fact]
    public async Task SecondAccountDoesNotOverwriteFirstAndSelectionSurvivesReload()
    {
        var store = Store();
        var first = await store.SaveAccountAsync("example.com", new("first", "one"), "Основной");
        var second = await store.SaveAccountAsync("example.com", new("second", "two"), "Второй");
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(2, (await store.GetAccountsAsync("example.com")).Count);
        Assert.True(await store.SetActiveAsync("example.com", first.Id));
        Assert.Equal("one", (await Store().GetAsync("example.com")).Password);
        Assert.Equal("two", (await Store().GetAccountAsync("example.com", second.Id)).Credential.Password);
        Assert.DoesNotContain("first", _preferences.Value);
        Assert.DoesNotContain("one", _preferences.Value);
    }

    [Fact]
    public async Task LegacyAccountIsPreservedWhenAddingSecondAndFailedWriteDoesNotEraseIt()
    {
        _secure.Values["cred:example.com"] = "{\"Login\":\"old\",\"Password\":\"old-password\"}";
        var store = Store();
        Assert.Equal("legacy", (await store.GetActiveAccountAsync("example.com")).Id);
        _secure.WriteError = new IOException();
        Assert.Null(await store.SaveAccountAsync("example.com", new("new", "new-password")));
        Assert.True(_secure.Values.ContainsKey("cred:example.com"));
        Assert.Equal("old-password", (await store.GetAsync("example.com")).Password);
        _secure.WriteError = null;
        await store.SaveAccountAsync("example.com", new("new", "new-password"));
        Assert.Equal(2, (await Store().GetAccountsAsync("example.com")).Count);
        Assert.Equal("old-password", (await store.GetAccountAsync("example.com", "legacy")).Credential.Password);
        Assert.False(_secure.Values.ContainsKey("cred:example.com"));
    }

    [Fact]
    public async Task RemovingActiveAccountDoesNotSilentlySwitchToAnotherAndRefreshCannotResurrectIt()
    {
        var store = Store();
        var first = await store.SaveAccountAsync("example.com", new("one", "password-one"));
        var second = await store.SaveAccountAsync("example.com", new("two", "password-two"));
        Assert.True(await store.RemoveAccountAsync("example.com", second.Id));
        Assert.Null(await store.GetActiveAccountAsync("example.com"));
        Assert.Single(await store.GetAccountsAsync("example.com"));
        Assert.Null(await store.SaveAccountAsync("example.com", second.Credential, accountId: second.Id, activate: false));
        Assert.Equal(first.Id, (await store.GetAccountsAsync("example.com")).Single().Id);
    }

    [Fact]
    public async Task SessionRefreshPreservesActiveAccountAndNeverExposesTokensInDescriptions()
    {
        var store = Store();
        var first = await store.SaveAccountAsync("example.com", new(null, null, new("libsocial", "token-one")), "Первый");
        var second = await store.SaveAccountAsync("example.com", new(null, null, new("libsocial", "token-two")), "Второй");
        await store.SaveAccountAsync("example.com", first.Credential with { Session = new("libsocial", "refreshed") },
            accountId: first.Id, activate: false);
        Assert.Equal(second.Id, (await Store().GetActiveAccountAsync("example.com")).Id);
        Assert.DoesNotContain("token-one", first.ToString());
        Assert.DoesNotContain("token-one", first.Credential.ToString());
        Assert.DoesNotContain("token-one", first.Credential.Session.ToString());
    }

    [Fact]
    public async Task RenameAfterRefreshPreservesLatestSessionAndActiveSelection()
    {
        var store = Store();
        var first = await store.SaveAccountAsync("example.com", new(null, null, new("litres", "old")), "Первый");
        var second = await store.SaveAccountAsync("example.com", new(null, null, new("litres", "second")), "Второй");
        await store.ReplaceSessionAsync("example.com", first.Id, first.Credential.Session, new("litres", "new"));
        Assert.True(await store.RenameAccountAsync("example.com", first.Id, "Переименован"));
        var renamed = await store.GetAccountAsync("example.com", first.Id);
        Assert.Equal("Переименован", renamed.Name);
        Assert.Equal("new", renamed.Credential.Session.AccessToken);
        Assert.Equal(second.Id, (await store.GetActiveAccountAsync("example.com")).Id);
    }

    private sealed class FakeSecureStorage : ISecureStorage
    {
        public Dictionary<string, string> Values { get; } = [];
        public Exception ReadError, WriteError, RemoveError;
        public int RemoveCalls;
        public Task<string> GetAsync(string key) => ReadError != null
            ? Task.FromException<string>(ReadError) : Task.FromResult(Values.GetValueOrDefault(key));
        public Task SetAsync(string key, string value)
        {
            if (WriteError != null) return Task.FromException(WriteError);
            Values[key] = value;
            return Task.CompletedTask;
        }
        public bool Remove(string key)
        {
            RemoveCalls++;
            if (RemoveError != null) throw RemoveError;
            return Values.Remove(key);
        }
    }

    private sealed class FakePreferences : IPreferences
    {
        public string Value = "";
        public Exception Error;
        public T Get<T>(string key, T defaultValue, string sharedName = null)
        {
            if (Error != null) throw Error;
            return (T)(object)Value;
        }
        public void Set<T>(string key, T value, string sharedName = null)
        {
            if (Error != null) throw Error;
            Value = (string)(object)value;
        }
    }
}
