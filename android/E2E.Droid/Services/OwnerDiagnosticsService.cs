using System.IO.Compression;
using System.Text;
using Elib2Ebook.DomainServices.Misc;

namespace E2E.Droid.Services;

public sealed class OwnerDiagnosticsException(string message) : InvalidOperationException(message);

/// <summary>Запись без маскировки по выбору владельца. Между запусками сохраняется только флаг режима.</summary>
public sealed class OwnerDiagnosticsService : IDisposable
{
    private const string EnabledKey = "OwnerDiagnosticsEnabled";
    private readonly IPreferences _preferences;
    private readonly ILogStorage _storage;
    private readonly Func<string, bool> _authorize;
    private readonly IPlatformServices _platform;
    private readonly string _root;
    private readonly Func<long> _availableBytes;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private FullDiagnosticTrace _capture;
    private FullDiagnosticTrace _lastStoppedCapture;
    private readonly HashSet<FullDiagnosticTrace> _authorizedCaptures = [];
    private const long AutoSaveSpaceReserve = 256L * 1024 * 1024;
    private bool _disposed;
    private int _generation;

    public OwnerDiagnosticsService(ILogStorage storage, IPlatformServices platform = null)
        : this(storage, AccountExportPasswordGate.IsAllowed,
            Path.Combine(FileSystem.AppDataDirectory, "logs", "full-private"), platform, preferences: Preferences.Default) { }

    internal OwnerDiagnosticsService(ILogStorage storage, Func<string, bool> authorize, string root, IPlatformServices platform = null,
        Func<long> availableBytes = null, IPreferences preferences = null)
    {
        _storage = storage; _authorize = authorize; _root = Path.GetFullPath(root); _platform = platform;
        _availableBytes = availableBytes ?? (() => new DriveInfo(_root).AvailableFreeSpace);
        _preferences = preferences;
        try
        {
            // Архивы старых версий остаются и после выключения. Их наличие не разрешает запись.
            if (_preferences?.Get(EnabledKey, false) == true)
                StartCapture(restoring: true, CancellationToken.None);
        }
        catch
        {
            ModeWarning = "Не удалось возобновить полный журнал. Запись остановлена. Включите её заново или отключите возобновление.";
        }
    }

    public event Action Changed;
    public FullDiagnosticTrace Capture { get { lock (_sync) return _capture; } }
    public bool IsEnabled => Capture != null;
    public string ModeWarning { get; private set; }
    public SavedFile LastAutoSavedArchive { get; private set; }
    public string LastAutoSaveError { get; private set; }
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
                StartCapture(restoring: false, ct);
            }
            Notify();
        }
        catch (OperationCanceledException) { throw; }
        catch (OwnerDiagnosticsException) { throw; }
        catch { throw new OwnerDiagnosticsException("Не удалось включить полный журнал. Проверьте свободное место на устройстве."); }
        finally { _gate.Release(); }
    }

    private void StartCapture(bool restoring, CancellationToken ct)
    {
        // Новый сеанс не включает файлы предыдущего запуска в автоматические снимки.
        var directory = Path.Combine(_root, "captures", "capture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var capture = new FullDiagnosticTrace(directory);
        try
        {
            var action = restoring ? "возобновлена" : "включена";
            capture.Write("session", $"PRIVATE: запись без маскировки {action} {DateTimeOffset.Now:O}. " +
                "В журнале могут быть логины, пароли, токены, cookies и содержимое книг.");
            WriteDeviceContext(capture);
            ct.ThrowIfCancellationRequested();
            if (capture.HasErrors) throw new IOException("Запись полного журнала недоступна.");
            if (!restoring) _preferences?.Set(EnabledKey, true);
            _authorizedCaptures.Add(capture);
            _capture = capture;
            ModeWarning = null;
        }
        catch { capture.Dispose(); _lastStoppedCapture = capture; throw; }
    }

    public void Disable() => StopCapture(dispose: false);

    private void StopCapture(bool dispose)
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = dispose;
            ++_generation;
            if (!dispose)
            {
                try
                {
                    _preferences?.Set(EnabledKey, false);
                    ModeWarning = null;
                }
                catch
                {
                    ModeWarning = "Запись остановлена, но сохранить настройку не удалось. Отключите возобновление ещё раз перед перезапуском.";
                }
            }
            var capture = _capture;
            if (capture != null)
            {
                capture.Write("session", $"Сеанс завершён {DateTimeOffset.Now:O}.");
                capture.Dispose();
                _lastStoppedCapture = capture;
            }
            // Экспорт не увидит выключенное состояние раньше, чем закроются файлы записи.
            _capture = null;
        }
        Notify();
    }

    /// <summary>Останавливает запись и сохраняет последний снимок без повторного запроса пароля.</summary>
    public async Task DisableAsync()
    {
        var capture = Capture;
        Disable();
        await AutoSaveAsync(capture, null);
    }

    /// <summary>Снимок уже разрешённого сеанса. Режим остаётся включён; исходные файлы не удаляются.</summary>
    public Task AutoSaveAsync(IEnumerable<string> reportLines = null) => AutoSaveAsync(Capture, reportLines);

    // Ссылка фиксируется при запуске операции: отменённое старое задание не экспортирует новый сеанс.
    internal async Task AutoSaveAsync(FullDiagnosticTrace capture, IEnumerable<string> reportLines)
    {
        lock (_sync)
            if (capture == null || !_authorizedCaptures.Contains(capture)) return;
        string staging = null;
        await _gate.WaitAsync();
        try
        {
            lock (_sync)
                if (!_authorizedCaptures.Contains(capture) || !Directory.Exists(capture.DirectoryPath)) return;
            // Сводка остаётся локально даже при отказе внешней папки или нехватке места на ZIP.
            if (reportLines != null)
                await File.WriteAllLinesAsync(Path.Combine(capture.DirectoryPath, "report-" + Guid.NewGuid().ToString("N") + ".txt"), reportLines);
            capture.Write("autosave", "Снимок текущего сеанса. Незавершённые HTTP-тела могут быть partial; запись продолжается, если режим включён.");
            var files = SnapshotFiles([capture.DirectoryPath]);
            var textFiles = files.Where(file => Path.GetExtension(file.Path) is ".log" or ".txt" or ".jsonl").ToArray();
            var bytes = files.Sum(file => file.Length);
            // Назначение может быть на том же внутреннем накопителе: нужен запас и на staging, и на его копию.
            RequireAutoSaveSpace(checked(2 * (bytes + bytes / 100 + textFiles.Sum(file => file.Length) + files.Length * 1024L)));
            if (!await _storage.EnsureWriteAccessAsync()) throw new IOException("Папка журналов недоступна.");
            staging = Path.Combine(_root, "exports", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            var name = BuildInfo.LogFileName(_platform?.AppVersion, ".zip");
            await WriteArchiveAsync(Path.Combine(staging, name), files, CancellationToken.None, true);
            await WriteTextSnapshotAsync(Path.Combine(staging, Path.ChangeExtension(name, ".txt")), textFiles);
            RequireAutoSaveSpace(Directory.EnumerateFiles(staging).Sum(file => new FileInfo(file).Length));
            var saved = await _storage.SaveTreeAsync(staging, file =>
            {
                file.Mime = Path.GetExtension(file.Name) == ".zip" ? "application/zip" : "text/plain";
                file.BookTitle = "Приватный полный журнал E2E";
                return file;
            }, CancellationToken.None, new SpaceProgress(() => RequireAutoSaveSpace()));
            var archive = saved.SingleOrDefault(file => Path.GetExtension(file.Name) == ".zip");
            if (saved.Count != 2 || archive == null || !saved.Any(file => Path.GetExtension(file.Name) == ".txt"))
                throw new IOException("Хранилище не подтвердило оба файла журнала.");
            LastAutoSavedArchive = archive;
            LastAutoSaveError = null;
        }
        catch
        {
            // Сообщения провайдера могут содержать секреты; книга не должна становиться ошибочной из-за отчёта.
            LastAutoSaveError = "Полный журнал не удалось сохранить в папку журналов. Исходная запись оставлена в приложении; проверьте доступ и свободное место.";
        }
        finally
        {
            if (staging != null) TryDeleteOwnedDirectory(Path.Combine(_root, "exports"), staging);
            _gate.Release();
            Notify();
        }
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
            var name = BuildInfo.LogFileName(_platform?.AppVersion, ".zip");
            await WriteArchiveAsync(Path.Combine(staging, name), SnapshotFiles(captures), ct);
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
            lock (_sync) { _lastStoppedCapture = null; _authorizedCaptures.Clear(); }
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

    private sealed record SnapshotFile(string Path, string EntryName, long Length);

    private sealed class SpaceProgress(Action check) : IProgress<StorageProgress>
    {
        // Синхронно: нехватка места должна откатить копию, а не упасть позже в UI-потоке.
        public void Report(StorageProgress value) => check();
    }

    private static SnapshotFile[] SnapshotFiles(IEnumerable<string> captures)
        => captures.SelectMany(capture => Directory.EnumerateFiles(capture, "*", new EnumerationOptions
            { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false })
            .Select(file => new SnapshotFile(file, Path.GetFileName(capture) + "/" +
                Path.GetRelativePath(capture, file).Replace(Path.DirectorySeparatorChar, '/'), new FileInfo(file).Length))).ToArray();

    private void RequireAutoSaveSpace(long outputBytes = 0)
    {
        if (_availableBytes() < checked(AutoSaveSpaceReserve + outputBytes))
            throw new IOException("Недостаточно места для снимка полного журнала.");
    }

    private async Task WriteTextSnapshotAsync(string path, IEnumerable<SnapshotFile> files)
    {
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await output.WriteAsync(Encoding.UTF8.GetBytes("ПРИВАТНЫЙ ПОЛНЫЙ ЖУРНАЛ E2E. Может содержать пароли и токены.\n" +
            "Снимок фиксированных длин файлов; активные тела могут быть неполными. HTTP-тела находятся в соседнем ZIP.\n"));
        foreach (var file in files)
        {
            await output.WriteAsync(Encoding.UTF8.GetBytes("\n=== " + file.EntryName + " ===\n"));
            await CopySnapshotAsync(file, output, CancellationToken.None, true);
        }
    }

    private async Task CopySnapshotAsync(SnapshotFile file, Stream output, CancellationToken ct, bool checkSpace)
    {
        await using var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[128 * 1024];
        var remaining = file.Length;
        while (remaining > 0)
        {
            if (checkSpace) RequireAutoSaveSpace();
            var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct);
            if (read == 0) throw new IOException("Файл полного журнала изменился во время сохранения.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            remaining -= read;
        }
    }

    private async Task WriteArchiveAsync(string path, IEnumerable<SnapshotFile> files, CancellationToken ct, bool activeSnapshot = false)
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
                "Внутренний сетевой обмен Android WebView может не входить в запись.\n" +
                (activeSnapshot ? "Автосохранение: снимок фиксированных длин файлов. Активные тела могут быть partial; запись продолжалась во время экспорта.\n" : ""));
            await stream.WriteAsync(text, ct);
        }
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var entry = archive.CreateEntry(file.EntryName, CompressionLevel.Fastest);
            await using var output = entry.Open();
            await CopySnapshotAsync(file, output, ct, activeSnapshot);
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

    // Завершение процесса закрывает файлы, но не меняет выбор владельца.
    public void Dispose() => StopCapture(dispose: true);
}
