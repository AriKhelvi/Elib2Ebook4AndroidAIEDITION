// ============================================================================
// E2E для Android — логины и пароли к сайтам в зашифрованном хранилище Android
// ----------------------------------------------------------------------------
// [AI-EDITION] Сгенерировано ИИ (Claude, Anthropic) под присмотром человека. Стабильность не гарантируется — см. android/README.md.
// ============================================================================

using System.Text.Json;
using Microsoft.Maui.Storage;

namespace E2E.Droid.Services;

public sealed record SiteSession(string Kind, string AccessToken, string RefreshToken = null,
    string DeviceId = null, DateTimeOffset? ExpiresAtUtc = null, string Subject = null)
{ public override string ToString() => "SiteSession { данные входа скрыты }"; }
public sealed record SiteCredential(string Login, string Password, SiteSession Session = null)
{ public override string ToString() => "SiteCredential { данные входа скрыты }"; }
public sealed record SiteAccount(string Id, string Name, SiteCredential Credential, bool IsActive = false)
{ public override string ToString() => "SiteAccount { данные входа скрыты }"; }

/// <summary>Логины к сайтам в зашифрованном хранилище Android (SecureStorage / Keystore).</summary>
public sealed class CredentialStore(ISecureStorage secureStorage, IPreferences preferences, ToastService toasts)
{
    private const string Prefix = "cred:";
    private const string AccountsPrefix = "cred-accounts:v1:";
    private const string HostsKey = "cred-hosts";
    private int _readErrorReported;
    private readonly SemaphoreSlim _gate = new(1, 1);
    public event Action Changed;
    private sealed record Accounts(string ActiveId, SiteAccount[] Items);

    public static string NormalizeHost(string url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        var host = uri.IdnHost.ToLowerInvariant();
        return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
    }

    public async Task<SiteCredential> GetAsync(string host)
        => (await GetActiveAccountAsync(host))?.Credential;

    public async Task<SiteAccount> GetActiveAccountAsync(string host)
        => (await GetAccountsAsync(host)).SingleOrDefault(account => account.IsActive);

    public async Task<SiteAccount> GetAccountAsync(string host, string accountId)
        => (await GetAccountsAsync(host)).SingleOrDefault(account => account.Id == accountId);

    /// <summary>Согласованный снимок только входов на сайты; ошибка чтения запрещает частичный экспорт.</summary>
    public async Task<AccountExportSnapshot> CaptureForExportAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var hosts = ReadHosts().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (hosts.Length > AccountExportFile.MaximumHosts)
                throw new AccountExportException("Сохранённых сайтов слишком много для одного экспорта.");
            var sites = new List<AccountExportSite>();
            foreach (var host in hosts)
            {
                ct.ThrowIfCancellationRequested();
                var accounts = await ReadAccounts(host);
                if (accounts.Items.Length == 0) continue;
                sites.Add(new AccountExportSite(host, accounts.ActiveId,
                    accounts.Items.Select(account => account with { IsActive = account.Id == accounts.ActiveId }).ToArray()));
            }
            ct.ThrowIfCancellationRequested();
            var snapshot = new AccountExportSnapshot(DateTimeOffset.UtcNow, sites.ToArray());
            AccountExportFile.Validate(snapshot);
            return snapshot;
        }
        catch (OperationCanceledException) { throw; }
        catch (AccountExportException) { throw; }
        catch { throw new AccountExportException("Не удалось прочитать все сохранённые входы. Разблокируйте устройство и повторите экспорт."); }
        finally { _gate.Release(); }
    }

    internal async Task<bool> HasAccountsDocumentAsync(string host)
        => await secureStorage.GetAsync(AccountsPrefix + host) != null;

    public async Task<IReadOnlyList<SiteAccount>> GetAccountsAsync(string host)
    {
        if (string.IsNullOrEmpty(host)) return [];
        await _gate.WaitAsync();
        try
        {
            var accounts = await ReadAccounts(host);
            return accounts.Items.Select(account => account with { IsActive = account.Id == accounts.ActiveId }).ToArray();
        }
        catch
        {
            ReportReadError();
            return [];
        }
        finally { _gate.Release(); }
    }

    /// <summary>false — хранилище отказало; вызывающий код не должен показывать успешное сохранение.</summary>
    public async Task<bool> SaveAsync(string host, SiteCredential credential)
        => await SaveAccountAsync(host, credential) != null;

    /// <summary>Без id обновляет только тот же логин; другой логин добавляет отдельный аккаунт.</summary>
    public async Task<SiteAccount> SaveAccountAsync(string host, SiteCredential credential, string name = null,
        string accountId = null, bool activate = true)
    {
        if (string.IsNullOrEmpty(host) || credential == null) return null;
        await _gate.WaitAsync();
        try
        {
            var accounts = await ReadAccounts(host);
            var existing = accountId == null
                ? accounts.Items.FirstOrDefault(item => !string.IsNullOrEmpty(credential.Login)
                    && item.Credential.Login == credential.Login && item.Credential.Session?.Kind == credential.Session?.Kind)
                : accounts.Items.SingleOrDefault(item => item.Id == accountId);
            // Обновление уже удалённого аккаунта (например, поздний refresh) не воскрешает его.
            if (accountId != null && existing == null) return null;
            // Другой ручной логин — другой аккаунт: история и начатые задания сохраняют прежний id.
            if (existing != null && credential.Session == null && existing.Credential.Login != credential.Login)
                existing = null;
            var account = new SiteAccount(existing?.Id ?? Guid.NewGuid().ToString("N"),
                string.IsNullOrWhiteSpace(name) ? existing?.Name ?? credential.Login ?? "Аккаунт" : name.Trim(), credential);
            var items = accounts.Items.Where(item => item.Id != account.Id).Append(account).ToArray();
            var activeId = activate ? account.Id : accounts.ActiveId;
            await WriteAccounts(host, new Accounts(activeId, items));
            return account with { IsActive = account.Id == activeId };
        }
        catch
        {
            // Сообщения исключений платформы не показываем: в них могут оказаться данные входа.
            toasts.Show("Не удалось сохранить вход в защищённом хранилище. Данные можно использовать для текущей загрузки", ToastKind.Error, 10);
            return null;
        }
        finally { _gate.Release(); Changed?.Invoke(); }
    }

    public async Task<bool> SetActiveAsync(string host, string accountId)
        => await ChangeAccounts(host, accounts => accountId == null || accounts.Items.Any(item => item.Id == accountId)
            ? accounts with { ActiveId = accountId } : null);

    public async Task<bool> RemoveAccountAsync(string host, string accountId)
        => await ChangeAccounts(host, accounts => new Accounts(accounts.ActiveId == accountId ? null : accounts.ActiveId,
            accounts.Items.Where(item => item.Id != accountId).ToArray()));

    public Task<bool> RenameAccountAsync(string host, string accountId, string name)
        => ChangeAccounts(host, accounts => accounts.Items.Any(item => item.Id == accountId) && !string.IsNullOrWhiteSpace(name)
            ? accounts with { Items = accounts.Items.Select(item => item.Id == accountId ? item with { Name = name.Trim() } : item).ToArray() }
            : null);

    /// <summary>Поздний refresh не заменяет сеанс, сохранённый новым входом в тот же аккаунт.</summary>
    internal async Task<SiteAccount> ReplaceSessionAsync(string host, string accountId, SiteSession expected, SiteSession replacement)
    {
        await _gate.WaitAsync();
        try
        {
            var accounts = await ReadAccounts(host);
            var account = accounts.Items.SingleOrDefault(item => item.Id == accountId);
            if (account == null) return null;
            if (account.Credential.Session != expected) return account;
            var changed = account with { Credential = account.Credential with { Session = replacement } };
            await WriteAccounts(host, accounts with { Items = accounts.Items.Select(item => item.Id == accountId ? changed : item).ToArray() });
            return changed;
        }
        catch { throw new InvalidOperationException("Не удалось сохранить обновлённый вход. Разблокируйте устройство и повторите попытку."); }
        finally { _gate.Release(); Changed?.Invoke(); }
    }

    private async Task<bool> ChangeAccounts(string host, Func<Accounts, Accounts> change)
    {
        if (string.IsNullOrEmpty(host)) return false;
        await _gate.WaitAsync();
        try
        {
            var changed = change(await ReadAccounts(host));
            if (changed == null) return false;
            await WriteAccounts(host, changed);
            return true;
        }
        catch
        {
            toasts.Show("Не удалось изменить сохранённый аккаунт. Разблокируйте устройство и повторите попытку", ToastKind.Error, 10);
            return false;
        }
        finally { _gate.Release(); Changed?.Invoke(); }
    }

    private async Task<Accounts> ReadAccounts(string host)
    {
        var json = await secureStorage.GetAsync(AccountsPrefix + host);
        if (json != null)
        {
            var accounts = JsonSerializer.Deserialize<Accounts>(json);
            if (accounts?.Items == null || accounts.Items.Any(item => item == null || item.Credential == null
                || string.IsNullOrWhiteSpace(item.Id)) || accounts.Items.Select(item => item.Id).Distinct().Count() != accounts.Items.Length
                || accounts.ActiveId != null && !accounts.Items.Any(item => item.Id == accounts.ActiveId))
                throw new InvalidDataException();
            return accounts;
        }
        var legacy = await secureStorage.GetAsync(Prefix + host);
        if (legacy == null) return new Accounts(null, []);
        var credential = JsonSerializer.Deserialize<SiteCredential>(legacy) ?? throw new InvalidDataException();
        // До успешной записи новой схемы старый ключ остаётся единственным источником.
        return new Accounts("legacy", [new SiteAccount("legacy", credential.Login ?? "Аккаунт", credential)]);
    }

    private async Task WriteAccounts(string host, Accounts accounts)
    {
        // Активный id и все секреты записываются одним значением; не бывает выбора без соответствующего сеанса.
        var hosts = ReadHosts().ToHashSet(StringComparer.Ordinal);
        hosts.Add(host);
        await secureStorage.SetAsync(AccountsPrefix + host, JsonSerializer.Serialize(accounts));
        preferences.Set(HostsKey, string.Join('\n', hosts.Order()));
        // Ошибка очистки старого ключа не отменяет уже сохранённые данные; новая схема всегда имеет приоритет.
        try { secureStorage.Remove(Prefix + host); } catch { }
    }

    public bool RemoveLegacy(string host)
    {
        try { secureStorage.Remove(Prefix + host); return true; }
        catch { return false; }
    }

    public bool Remove(string host)
    {
        if (string.IsNullOrEmpty(host)) return false;
        // Старый синхронный вызов не блокирует UI и не пересекается с записью нового аккаунта.
        // Новые экраны используют RemoveAccountAsync.
        if (!_gate.Wait(0)) return false;

        try
        {
            // Отсутствующий ключ тоже можно убрать из списка, но при ошибке Keystore список сохраняем.
            secureStorage.Remove(Prefix + host);
            secureStorage.Remove(AccountsPrefix + host);
            preferences.Set(HostsKey, string.Join('\n', ReadHosts().Where(h => h != host)));
            return true;
        }
        catch
        {
            toasts.Show("Не удалось удалить вход из защищённого хранилища. Повторите попытку после разблокировки устройства", ToastKind.Error, 10);
            return false;
        }
        finally { _gate.Release(); Changed?.Invoke(); }
    }

    public IReadOnlyList<string> Hosts
    {
        get
        {
            try { return ReadHosts(); }
            catch
            {
                ReportReadError();
                return [];
            }
        }
    }

    private string[] ReadHosts()
        => preferences.Get(HostsKey, string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private void ReportReadError()
    {
        // При открытии настроек читается сразу несколько записей: одного предупреждения достаточно.
        if (Interlocked.Exchange(ref _readErrorReported, 1) == 0)
        {
            toasts.Show("Не удалось прочитать сохранённый вход. Разблокируйте устройство или введите логин и пароль заново", ToastKind.Error, 10);
        }
    }
}
