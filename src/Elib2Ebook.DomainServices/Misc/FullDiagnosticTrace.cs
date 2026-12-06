using System.Text;
using System.Diagnostics;

namespace Elib2Ebook.DomainServices.Misc;

/// <summary>
/// Отдельный приватный журнал владельца. Здесь намеренно сохраняются реквизиты доступа и тела ответов.
/// Обычный ILogger не используется. Ошибка диагностического диска не прерывает скачивание.
/// </summary>
public sealed class FullDiagnosticTrace : IDisposable
{
    private readonly object _gate = new();
    private readonly HashSet<BodyCapture> _bodies = [];
    private readonly string _instance = Guid.NewGuid().ToString("N")[..8];
    private StreamWriter _manifest;
    private bool _disposed;
    private bool _hasErrors;
    private string _lastError;
    private long _sequence;
    private bool _spaceStopped;
    private long _bytesSinceSpaceCheck;
    private long _lastSpaceCheck;
    private const long FreeSpaceReserve = 256L * 1024 * 1024;

    public FullDiagnosticTrace(string directory)
    {
        DirectoryPath = Path.GetFullPath(directory);
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            _manifest = new StreamWriter(new FileStream(Path.Combine(DirectoryPath, "manifest.log"),
                FileMode.Append, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
            Write("session", "Полная приватная диагностика включена. Содержит пароли, токены, Cookie и тексты произведений.\n"
                + "Тела сохраняются без ограничения размера, потоково в *.bin. Это байты HttpContent после распаковки транспортом, а не TLS/HTTP wire dump.\n"
                + "Непрочитанное тело помечается partial. При раздельных сетевых бюджетах все тела записываются вместе с чтением вызывающим кодом, чтобы сохранить HTTP-статус ошибки. Для клиентов без этой политики чтение ошибки вперёд ограничено 10 секундами.\n"
                + "Заголовки показаны на границе HTTP-транспорта; CookieContainer указан отдельно, поскольку транспорт подставляет его позднее.");
        }
        catch (Exception error) { RecordErrorLocked("Не удалось создать приватный журнал", error); }
    }

    public string DirectoryPath { get; }
    public bool HasErrors { get { lock (_gate) return _hasErrors; } }
    /// <summary>Содержит необработанное исключение; нельзя выводить в обычный журнал или пользовательский интерфейс.</summary>
    public string LastError { get { lock (_gate) return _lastError; } }
    internal bool IsActive { get { lock (_gate) return !_disposed && !_spaceStopped && _manifest != null; } }
    internal string NextRequestId() => _instance + "-" + Interlocked.Increment(ref _sequence).ToString("D6");

    public void Write(string category, string text)
    {
        lock (_gate)
        {
            if (_disposed || _spaceStopped || !EnsureSpaceLocked(Encoding.UTF8.GetByteCount(text ?? ""))) return;
            WriteLocked(category, text);
        }
    }

    private bool EnsureSpaceLocked(int incomingBytes)
    {
        if (_spaceStopped) return false;
        _bytesSinceSpaceCheck += incomingBytes;
        if (_lastSpaceCheck != 0 && _bytesSinceSpaceCheck < 4 * 1024 * 1024
            && Stopwatch.GetElapsedTime(_lastSpaceCheck) < TimeSpan.FromSeconds(1)) return true;
        _lastSpaceCheck = Stopwatch.GetTimestamp();
        _bytesSinceSpaceCheck = 0;
        try
        {
            var free = new DriveInfo(DirectoryPath).AvailableFreeSpace;
            if (free >= FreeSpaceReserve + incomingBytes) return true;
            RecordErrorLocked($"Полная запись остановлена: мало места; free_bytes={free}; reserve_bytes={FreeSpaceReserve}",
                new IOException("Диагностика остановлена, чтобы сохранить место для скачивания. Тела записаны не полностью."));
        }
        catch (Exception error) { RecordErrorLocked("Полная запись остановлена: не удалось проверить свободное место", error); }
        _spaceStopped = true;
        foreach (var body in _bodies.ToArray()) body.FinishLocked(false, "capture stopped: free disk space reserve", null);
        return false;
    }

    private void WriteLocked(string category, string text)
    {
        if (_manifest == null) return;
        try
        {
            _manifest.WriteLine($"[{DateTimeOffset.UtcNow:O}] [{category}]");
            _manifest.WriteLine(text);
            _manifest.WriteLine();
        }
        catch (Exception error)
        {
            _hasErrors = true;
            _lastError = "Ошибка записи manifest.log\n" + error;
            // После сбоя AutoFlush дальнейшие записи не считаем надёжными.
            try { _manifest.Dispose(); } catch { }
            _manifest = null;
        }
    }

    internal void RecordError(string message, Exception error)
    {
        lock (_gate)
        {
            if (_disposed) return;
            RecordErrorLocked(message, error);
        }
    }

    private void RecordErrorLocked(string message, Exception error)
    {
        _hasErrors = true;
        _lastError = message + "\n" + error;
        WriteLocked("capture-error", _lastError);
    }

    internal BodyCapture BeginBody(string requestId, string direction, long? expectedLength)
    {
        lock (_gate)
        {
            var capture = new BodyCapture(this, requestId + "." + direction + ".bin", expectedLength);
            if (!_disposed && !_spaceStopped)
            {
                _bodies.Add(capture);
                capture.OpenLocked();
            }
            return capture;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var body in _bodies.ToArray()) body.FinishLocked(false, "trace stopped before body completed", null);
            WriteLocked("session", "Полная диагностика остановлена. capture_errors=" + _hasErrors);
            _disposed = true;
            try { _manifest?.Dispose(); }
            catch (Exception error)
            {
                _hasErrors = true;
                _lastError = "Не удалось закрыть manifest.log\n" + error;
            }
            _manifest = null;
        }
    }

    internal sealed class BodyCapture(FullDiagnosticTrace owner, string name, long? expectedLength)
    {
        private FileStream _file;
        private long _observed;
        private long _saved;
        private bool _finished;
        private bool _failed;

        internal void OpenLocked()
        {
            owner.WriteLocked("body-start", $"file={name}; expected_bytes={expectedLength?.ToString() ?? "unknown"}");
            try
            {
                _file = new FileStream(Path.Combine(owner.DirectoryPath, name), FileMode.CreateNew,
                    FileAccess.Write, FileShare.Read, 1, FileOptions.SequentialScan);
            }
            catch (Exception error)
            {
                _failed = true;
                owner.RecordErrorLocked("Не удалось создать тело " + name, error);
            }
        }

        internal void Append(ReadOnlySpan<byte> bytes)
        {
            lock (owner._gate)
            {
                if (_finished || owner._disposed || owner._spaceStopped || bytes.IsEmpty) return;
                if (!owner.EnsureSpaceLocked(bytes.Length)) return;
                _observed += bytes.Length;
                if (_file == null) return;
                try
                {
                    _file.Write(bytes);
                    _saved += bytes.Length;
                }
                catch (Exception error)
                {
                    _failed = true;
                    owner.RecordErrorLocked("Не удалось записать тело " + name, error);
                    CloseLocked();
                }
            }
        }

        internal void Finish(bool complete, string reason, Exception error = null)
        {
            lock (owner._gate) FinishLocked(complete, reason, error);
        }

        internal void FinishLocked(bool complete, string reason, Exception error)
        {
            if (_finished) return;
            _finished = true;
            CloseLocked();
            owner._bodies.Remove(this);
            if (owner._disposed) return;
            var lengthMatches = expectedLength == null || expectedLength == _observed;
            owner.WriteLocked("body-end", $"file={name}; state={(complete && !_failed && lengthMatches ? "complete" : "partial")}; "
                + $"source_complete={complete}; observed_bytes={_observed}; saved_bytes={_saved}; "
                + $"expected_bytes={expectedLength?.ToString() ?? "unknown"}; capture_error={_failed}; reason={reason}"
                + (error == null ? "" : "\n" + error));
        }

        private void CloseLocked()
        {
            try { _file?.Dispose(); }
            catch (Exception error)
            {
                _failed = true;
                owner.RecordErrorLocked("Не удалось закрыть тело " + name, error);
            }
            _file = null;
        }
    }
}
