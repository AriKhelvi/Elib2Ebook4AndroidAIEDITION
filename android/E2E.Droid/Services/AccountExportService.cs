using System.Security.Cryptography;

namespace E2E.Droid.Services;

public sealed class AccountExportService
{
    private readonly CredentialStore _credentials;
    private readonly ILogStorage _storage;
    private readonly Func<string, bool> _authorize;
    private readonly Func<string> _directory;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AccountExportService(CredentialStore credentials, ILogStorage storage)
        : this(credentials, storage, AccountExportPasswordGate.IsAllowed, () => TemporaryWorkspace.DiagnosticsDirectory) { }

    internal AccountExportService(CredentialStore credentials, ILogStorage storage, Func<string, bool> authorize, Func<string> directory)
    { _credentials = credentials; _storage = storage; _authorize = authorize; _directory = directory; }

    public async Task<SavedFile> ExportAsync(string password, CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct)) throw new AccountExportException("Экспорт входов уже выполняется.");
        byte[] encrypted = null;
        string directory = null;
        try
        {
            if (!await Task.Run(() => _authorize(password), ct)) throw new AccountExportException("Неверный пароль экспорта.");
            if (!await _storage.EnsureWriteAccessAsync()) throw new AccountExportException("Нет доступа к папке журналов. Выберите папку в «Отладке».");
            ct.ThrowIfCancellationRequested();
            var snapshot = await _credentials.CaptureForExportAsync(ct);
            encrypted = await Task.Run(() => AccountExportFile.Encrypt(snapshot, password), ct);
            ct.ThrowIfCancellationRequested();
            directory = Path.Combine(_directory(), "accounts-export-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var name = $"E2E-accounts-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.e2eaccounts";
            await File.WriteAllBytesAsync(Path.Combine(directory, name), encrypted, ct);
            var files = await _storage.SaveTreeAsync(directory, file =>
            {
                file.Mime = "application/octet-stream";
                file.BookTitle = "Зашифрованные входы E2E";
                return file;
            }, ct);
            if (files.Count != 1) throw new AccountExportException("Хранилище не подтвердило сохранение файла входов.");
            return files[0];
        }
        catch (OperationCanceledException) { throw; }
        catch (AccountExportException) { throw; }
        catch { throw new AccountExportException("Не удалось сохранить экспорт входов. Проверьте доступ к папке журналов и свободное место."); }
        finally
        {
            if (encrypted != null) CryptographicOperations.ZeroMemory(encrypted);
            if (directory != null)
            {
                // Здесь могли появиться только зашифрованные байты и только в каталоге этого вызова.
                try { Directory.Delete(directory, recursive: true); } catch { }
            }
            _gate.Release();
        }
    }
}
