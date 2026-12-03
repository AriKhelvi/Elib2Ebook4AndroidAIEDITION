using System.IO.Compression;
using System.Text;
using Elib2Ebook.DomainServices.Misc;

namespace E2E.Droid.Services;

public sealed class OwnerDiagnosticsException(string message) : InvalidOperationException(message);

/// <summary>Явно включаемая запись без маскировки. Разрешение живёт только в памяти этого процесса.</summary>
public sealed class OwnerDiagnosticsService : IDisposable
{
    private readonly ILogStorage _storage;
    private readonly Func<string, bool> _authorize;
    private readonly IPlatformServices _platform;
    private readonly string _root;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private FullDiagnosticTrace _capture;
    private FullDiagnosticTrace _lastStoppedCapture;
    private bool _disposed;
    private int _generation;

    public OwnerDiagnosticsService(ILogStorage storage, IPlatformServices platform = null)
        : this(storage, AccountExportPasswordGate.IsAllowed,
            Path.Combine(FileSystem.AppDataDirectory, "logs", "full-private"), platform) { }

    internal OwnerDiagnosticsService(ILogStorage storage, Func<string, bool> authorize, string root, IPlatformServices platform = null)
    { _storage = storage; _authorize = authorize; _root = Path.GetFullPath(root); _platform = platform; }

    public event Action Changed;
    public FullDiagnosticTrace Capture { get { lock (_sync) return _capture; } }
    public bool IsEnabled => Capture != null;
    public bool HasCaptureErrors { get { lock (_sync) return (_capture ?? _lastStoppedCapture)?.HasErrors == true; } }
    public bool HasCapture
    {
        get
        {
            try { return CaptureDirectories().Any(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    public async Task EnableAsync(string password, CancellationToken ct = default)
    {
        await EnterAsync(ct);
        int generation;
        lock (_sync) generation = _generation;
        try
        {
            await AuthorizeAsync(password, ct);
            lock (_sync)
            {
                ct.ThrowIfCancellationRequested();
                if (_disposed || generation != _generation) throw new OperationCanceledException(ct);
                if (_capture != null) return;
                var directory = Path.Combine(_root, "captures", "capture-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                var capture = new FullDiagnosticTrace(directory);
                try
                {
                    capture.Write("session", $"PRIVATE: запись без маскировки включена {DateTimeOffset.Now:O}. " +
                        "В журнале могут быть логины, пароли, токены, cookies и содержимое книг. Разрешение не сохраняется после перезапуска.");
                    WriteDeviceContext(capture);
                    ct.ThrowIfCancellationRequested();
                    if (capture.HasErrors) throw new IOException("Запись полного журнала недоступна.");
                    _capture = capture;
                }
                catch { capture.Dispose(); _lastStoppedCapture = capture; throw; }
            }
            Notify();
        }
        catch (OperationCanceledException) { throw; }
        catch (OwnerDiagnosticsException) { throw; }
        catch { throw new OwnerDiagnosticsException("Не удалось включить полный журнал. Проверьте свободное место на устройстве."); }
        finally { _gate.Release(); }
    }

    public void Disable()
    {
        FullDiagnosticTrace capture;
        lock (_sync)
        {
            ++_generation;
            capture = _capture;
            if (capture != null)
            {
                capture.Write("session", $"Запись отключена {DateTimeOffset.Now:O}.");
                capture.Dispose();
                _lastStoppedCapture = capture;
            }
            // Экспорт не увидит выключенное состояние раньше, чем закроются файлы записи.
            _capture = null;
        }
        Notify();
    }

    /// <summary>Экспорт не удаляет исходную запись. ZIP намеренно открыт: это отдельный приватный файл.</summary>
    public async Task<SavedFile> ExportAsync(string password, CancellationToken ct = default)
    {
        await EnterAsync(ct);
        string staging = null;
        try
        {
            await AuthorizeAsync(password, ct);
            RequireStopped();
            var captures = CaptureDirectories().ToArray();
            if (captures.Length == 0) throw new OwnerDiagnosticsException("Полных журналов пока нет.");
            if (!await _storage.EnsureWriteAccessAsync())
                throw new OwnerDiagnosticsException("Нет доступа к папке журналов. Выберите папку в «Отладке».");
            ct.ThrowIfCancellationRequested();
            staging = Path.Combine(_root, "exports", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            var name = $"E2E-PRIVATE-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.zip";
            await WriteArchiveAsync(Path.Combine(staging, name), captures, ct);
            var saved = await _storage.SaveTreeAsync(staging, file =>
            {
                file.Mime = "application/zip";
                file.BookTitle = "Приватный полный журнал E2E";
                return file;
            }, ct);
            if (saved.Count != 1) throw new OwnerDiagnosticsException("Хранилище не подтвердило сохранение полного журнала.");
            return saved[0];
        }
        catch (OperationCanceledException) { throw; }
        catch (OwnerDiagnosticsException) { throw; }
        catch { throw new OwnerDiagnosticsException("Не удалось сохранить полный журнал. Проверьте папку журналов и свободное место."); }
        finally
        {
            if (staging != null) TryDeleteOwnedDirectory(Path.Combine(_root, "exports"), staging);
            _gate.Release();
        }
    }

    public async Task ClearAsync(string password, CancellationToken ct = default)
    {
        await EnterAsync(ct);
        try
        {
            await AuthorizeAsync(password, ct);
            RequireStopped();
            foreach (var directory in CaptureDirectories().ToArray())
            {
                ct.ThrowIfCancellationRequested();
                DeleteOwnedDirectory(Path.Combine(_root, "captures"), directory);
            }
            lock (_sync) _lastStoppedCapture = null;
            Notify();
        }
        catch (OperationCanceledException) { throw; }
        catch (OwnerDiagnosticsException) { throw; }
        catch { throw new OwnerDiagnosticsException("Не удалось удалить все приватные журналы из приложения."); }
        finally { _gate.Release(); }
    }

    private async Task EnterAsync(CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct)) throw new OwnerDiagnosticsException("Операция с полным журналом уже выполняется.");
    }

    private async Task AuthorizeAsync(string password, CancellationToken ct)
    {
        if (!await Task.Run(() => _authorize(password), ct)) throw new OwnerDiagnosticsException("Неверный пароль экспорта.");
        ct.ThrowIfCancellationRequested();
    }

    private void RequireStopped()
    {
        lock (_sync)
        {
            if (_disposed) throw new OwnerDiagnosticsException("Сервис полного журнала уже закрыт.");
            if (_capture != null) throw new OwnerDiagnosticsException("Сначала выключите запись полного журнала.");
        }
    }

    private void WriteDeviceContext(FullDiagnosticTrace capture)
    {
        capture.Write("build", $"E2E {_platform?.AppVersion ?? "?"}; сборка {_platform?.BuildNumber ?? "?"}; " +
            $"ядро {BuildInfo.CoreVersion}; коммит {BuildInfo.Commit}; ОС {Environment.OSVersion}; " +
            $".NET {Environment.Version}; часовой пояс {TimeZoneInfo.Local.Id}");
        if (_platform == null) return;
        try
        {
            foreach (var item in _platform.DescribeDevice()) capture.Write("device", item.Key + ": " + item.Value);
        }
        catch (Exception error) { capture.Write("device-error", error.ToString()); }
        try { capture.Write("network", _platform.DescribePrivateNetwork()); }
        catch (Exception error) { capture.Write("network-error", error.ToString()); }
    }

    private IEnumerable<string> CaptureDirectories()
    {
        var directory = Path.Combine(_root, "captures");
        if (!Directory.Exists(directory)) return [];
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return [];
        return Directory.EnumerateDirectories(directory, "capture-*", SearchOption.TopDirectoryOnly)
            .Where(path => Guid.TryParseExact(Path.GetFileName(path)["capture-".Length..], "N", out _) &&
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0);
    }

    private static async Task WriteArchiveAsync(string path, IEnumerable<string> captures, CancellationToken ct)
    {
        await using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var archive = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8);
        var notice = archive.CreateEntry("READ-ME-PRIVATE.txt", CompressionLevel.Fastest);
        await using (var stream = notice.Open())
        {
            var text = Encoding.UTF8.GetBytes("ПРИВАТНЫЙ ПОЛНЫЙ ЖУРНАЛ E2E\n" +
                "Этот ZIP НЕ зашифрован. Пароль защищает включение и экспорт в приложении, но не этот файл.\n" +
                "Здесь могут находиться пароли, cookies, токены, личные данные и содержимое книг. Не публикуйте архив.\n" +
                "Запись содержит данные новых операций приложения во время явно включённого режима. " +
                "Частичные/непрочитанные тела и ошибки записи отмечены в журнале. " +
                "Внутренний сетевой обмен Android WebView может не входить в запись.\n");
            await stream.WriteAsync(text, ct);
        }
        foreach (var capture in captures)
        {
            foreach (var file in Directory.EnumerateFiles(capture, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
            }))
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(capture, file).Replace(Path.DirectorySeparatorChar, '/');
                var entry = archive.CreateEntry(Path.GetFileName(capture) + "/" + relative, CompressionLevel.Fastest);
                await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,
                    128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var output = entry.Open();
                await input.CopyToAsync(output, 128 * 1024, ct);
            }
        }
    }

    private static void DeleteOwnedDirectory(string parent, string directory)
    {
        var root = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var target = Path.GetFullPath(directory);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetDirectoryName(target), root, comparison) ||
            (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Каталог вне приватного хранилища.");
        // Удаление не следует по ссылкам; каждый каталог — собственный GUID внутри фиксированного корня.
        Directory.Delete(target, recursive: true);
    }

    private static void TryDeleteOwnedDirectory(string parent, string directory)
    { try { if (Directory.Exists(directory)) DeleteOwnedDirectory(parent, directory); } catch { } }

    private void Notify()
    { try { Changed?.Invoke(); } catch { /* Обновление экрана не должно останавливать запись. */ } }

    public void Dispose()
    {
        lock (_sync) _disposed = true;
        Disable();
    }
}
