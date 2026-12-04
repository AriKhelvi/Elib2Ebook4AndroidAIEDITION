using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Elib2Ebook.DomainServices.Misc;

namespace Elib2Ebook.DomainServices.Http;

/// <summary>Приватная потоковая запись непосредственно перед транспортом, после очистки заголовков по origin.</summary>
public sealed class FullDiagnosticHandler(FullDiagnosticTrace trace, CookieContainer cookies = null) : DelegatingHandler
{
    private const int BufferSize = 64 * 1024;
    private static readonly TimeSpan ErrorBodyBudget = TimeSpan.FromSeconds(10);
    private static readonly HttpRequestOptionsKey<bool> DeferredErrorBody = new("Elib2Ebook.DeferredDiagnosticErrorBody");

    internal static void DeferErrorBodyPrefetch(HttpRequestMessage request) => request.Options.Set(DeferredErrorBody, true);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (trace?.IsActive != true) return await base.SendAsync(request, ct);
        var id = trace.NextRequestId();
        trace.Write("http-request " + id, DescribeRequest(request));
        var originalRequestContent = request.Content;
        RequestContent requestContent = null;
        HttpResponseMessage response = null;
        try
        {
            if (originalRequestContent != null)
            {
                requestContent = new RequestContent(originalRequestContent,
                    trace.BeginBody(id, "request", originalRequestContent.Headers.ContentLength));
                request.Content = requestContent;
            }
            response = await base.SendAsync(request, ct);
            trace.Write("http-response " + id, DescribeResponse(response));
            if (response.Content != null && trace.IsActive)
            {
                var content = new ResponseContent(response.Content, trace,
                    trace.BeginBody(id, "response", response.Content.Headers.ContentLength), id,
                    () =>
                    {
                        try { trace.Write("http-trailers " + id, Headers(response.TrailingHeaders)); }
                        catch (Exception error) { trace.RecordError("Не удалось записать конечные заголовки ответа", error); }
                    });
                response.Content = content;
                // Защита/ошибка часто проверяется только по статусу и сразу Dispose.
                // Префикс восстанавливается из временного файла; успешный ответ не читаем заранее.
                if (!response.IsSuccessStatusCode && request.Method != HttpMethod.Head)
                {
                    // Бюджет заголовков заканчивается до чтения тела. Иначе зависшая
                    // страница 403/429 превратит уже известный HTTP-отказ в таймаут.
                    if (request.Options.TryGetValue(DeferredErrorBody, out var deferred) && deferred)
                        trace.Write("body-prefetch " + id, "deferred: status preserved; body captured only when caller reads; unread body is partial");
                    else await content.CaptureErrorBodyAsync(ErrorBodyBudget, ct);
                }
            }
            return response;
        }
        catch (Exception error)
        {
            trace.Write("http-error " + id, error.ToString());
            try { response?.Dispose(); }
            catch (Exception cleanupError) { trace.Write("http-cleanup-error " + id, cleanupError.ToString()); }
            throw;
        }
        finally
        {
            if (requestContent != null)
            {
                if (ReferenceEquals(request.Content, requestContent)) request.Content = originalRequestContent;
                requestContent.Dispose(); // Исходным request content по-прежнему владеет caller.
            }
        }
    }

    private string DescribeRequest(HttpRequestMessage request)
    {
        var text = new StringBuilder().Append(request.Method).Append(' ').Append(request.RequestUri?.OriginalString)
            .Append(" HTTP/").AppendLine(request.Version.ToString()).Append(Headers(request.Headers));
        if (request.Content != null) text.Append(Headers(request.Content.Headers));
        if (cookies != null && request.RequestUri is { IsAbsoluteUri: true } uri)
        {
            try { text.Append("CookieContainer-for-request: ").AppendLine(cookies.GetCookieHeader(uri)); }
            catch (Exception error) { trace.RecordError("Не удалось прочитать CookieContainer для приватного журнала", error); }
        }
        return text.ToString();
    }

    private static string DescribeResponse(HttpResponseMessage response) =>
        $"HTTP/{response.Version} {(int)response.StatusCode} {response.ReasonPhrase}\n"
        + $"Final-Request-URL: {response.RequestMessage?.RequestUri?.OriginalString}\n"
        + Headers(response.Headers) + (response.Content == null ? "" : Headers(response.Content.Headers));

    private static string Headers(HttpHeaders headers)
    {
        var result = new StringBuilder();
        foreach (var header in headers.NonValidated)
            foreach (var value in header.Value) result.Append(header.Key).Append(": ").AppendLine(value);
        return result.ToString();
    }

    private static void CopyHeaders(HttpContent source, HttpContent destination)
    {
        foreach (var header in source.Headers.NonValidated)
            destination.Headers.TryAddWithoutValidation(header.Key, header.Value);
    }

    private sealed class RequestContent : HttpContent
    {
        private readonly HttpContent _source;
        private readonly FullDiagnosticTrace.BodyCapture _body;
        public RequestContent(HttpContent source, FullDiagnosticTrace.BodyCapture body)
        {
            _source = source;
            _body = body;
            CopyHeaders(source, this);
        }
        protected override bool TryComputeLength(out long length)
        {
            length = _source.Headers.ContentLength ?? 0;
            return _source.Headers.ContentLength.HasValue;
        }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) => SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context, CancellationToken ct)
        {
            try
            {
                using var tee = new RecordingWriteStream(stream, _body);
                await _source.CopyToAsync(tee, context, ct);
                _body.Finish(true, "request content serialization completed");
            }
            catch (Exception error)
            {
                _body.Finish(false, "request content serialization failed", error);
                throw;
            }
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) _body.Finish(false, "transport did not finish consuming request content");
            base.Dispose(disposing);
        }
    }

    private sealed class ResponseContent : HttpContent
    {
        private readonly HttpContent _source;
        private readonly FullDiagnosticTrace _trace;
        private readonly FullDiagnosticTrace.BodyCapture _body;
        private readonly string _id;
        private readonly Action _trailers;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly object _gate = new();
        private Task<Stream> _stream;
        private bool _disposed;

        public ResponseContent(HttpContent source, FullDiagnosticTrace trace, FullDiagnosticTrace.BodyCapture body, string id, Action trailers)
        {
            _source = source;
            _trace = trace;
            _body = body;
            _id = id;
            _trailers = trailers;
            CopyHeaders(source, this);
        }

        private Task<Stream> GetStream(CancellationToken ct)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _stream ??= CreateStream(ct);
            }
        }

        private async Task<Stream> CreateStream(CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            try
            {
                var source = await _source.ReadAsStreamAsync(linked.Token);
                var stream = new RecordingReadStream(source, _body, _trailers);
                lock (_gate)
                {
                    if (_disposed) { stream.Dispose(); throw new ObjectDisposedException(nameof(ResponseContent)); }
                }
                return stream;
            }
            catch (Exception error)
            {
                _body.Finish(false, "opening response stream failed", error);
                throw;
            }
        }

        internal async Task CaptureErrorBodyAsync(TimeSpan budget, CancellationToken ct)
        {
            if (!_trace.IsActive) return;
            if (!HasReplaySpace()) return;
            FileStream spool;
            try
            {
                // Вне папки экспорта: остановка trace не закрывает replay, нужный продолжающемуся скачиванию.
                spool = new FileStream(Path.Combine(Path.GetTempPath(), "e2e-diagnostic-replay-" + Guid.NewGuid().ToString("N") + ".tmp"),
                    FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, 1,
                    FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan);
            }
            catch (Exception error)
            {
                _trace.RecordError("Не удалось создать временный файл для чтения тела ошибки; тело будет записано при чтении caller", error);
                return;
            }

            var started = Stopwatch.GetTimestamp();
            long prefixLength = 0;
            Stream source = null;
            byte[] buffer = null;
            Task<int> pendingRead = null;
            var transferred = false;
            long checkedPrefix = 0;
            try
            {
                var opening = GetStream(_lifetime.Token);
                ObserveFault(opening);
                try { source = await opening.WaitAsync(budget, ct); }
                catch (TimeoutException)
                {
                    _trace.Write("body-prefetch " + _id, "partial: 10s budget reached while opening error response stream; caller can continue reading");
                    return;
                }
                catch (Exception error) when (!ct.IsCancellationRequested)
                {
                    _trace.Write("body-prefetch " + _id, "partial: opening error response stream failed\n" + error);
                    return; // Тот же faulted task возвращается caller при чтении content.
                }
                buffer = new byte[BufferSize];
                while (_trace.IsActive)
                {
                    if (prefixLength - checkedPrefix >= 4 * 1024 * 1024)
                    {
                        if (!HasReplaySpace()) break;
                        checkedPrefix = prefixLength;
                    }
                    var remaining = budget - Stopwatch.GetElapsedTime(started);
                    if (remaining <= TimeSpan.Zero)
                    {
                        _trace.Write("body-prefetch " + _id, "partial: 10s error response prefetch budget reached; caller can continue reading");
                        break;
                    }
                    pendingRead = source.ReadAsync(buffer.AsMemory(), _lifetime.Token).AsTask();
                    ObserveFault(pendingRead);
                    int count;
                    try { count = await pendingRead.WaitAsync(remaining, ct); }
                    catch (TimeoutException)
                    {
                        _trace.Write("body-prefetch " + _id, "partial: 10s budget reached; pending read preserved for caller");
                        break;
                    }
                    catch (Exception error) when (!ct.IsCancellationRequested)
                    {
                        _trace.Write("body-prefetch " + _id, "partial: source failed; same read failure preserved for caller\n" + error);
                        break;
                    }
                    if (count == 0) { pendingRead = null; break; }
                    try
                    {
                        await spool.WriteAsync(buffer.AsMemory(0, count), ct);
                        prefixLength += count;
                        pendingRead = null;
                    }
                    catch (Exception error) when (!ct.IsCancellationRequested)
                    {
                        // Успешно записанный префикс ограничен prefixLength. Текущий блок ещё целиком в buffer.
                        _trace.RecordError("Не удалось сохранить временный префикс ответа; чтение вперёд остановлено", error);
                        break;
                    }
                }
                ct.ThrowIfCancellationRequested();
                // RandomAccess в replay читает с явным смещением: не нужен Seek/Flush после диагностической записи.
                var replay = new PrefixReplayStream(spool, prefixLength, source, buffer, pendingRead,
                    error => _trace.RecordError("Не удалось закрыть временный файл диагностического replay", error));
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    _stream = Task.FromResult<Stream>(replay);
                }
                transferred = true;
            }
            finally
            {
                if (!transferred)
                {
                    try { spool.Dispose(); }
                    catch (Exception error) { _trace.RecordError("Не удалось закрыть временный файл тела ошибки", error); }
                }
            }
        }

        private bool HasReplaySpace()
        {
            try
            {
                if (new DriveInfo(Path.GetTempPath()).AvailableFreeSpace >= 256L * 1024 * 1024 + BufferSize) return true;
                _trace.RecordError("Чтение тела ошибки вперёд остановлено: мало места для временного replay",
                    new IOException("Оставлен резерв 256 MiB. Остаток тела записывается при чтении вызывающим кодом."));
            }
            catch (Exception error) { _trace.RecordError("Не удалось проверить свободное место временного replay", error); }
            return false;
        }

        private static void ObserveFault(Task task) => _ = task.ContinueWith(completed => _ = completed.Exception,
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        protected override bool TryComputeLength(out long length)
        {
            length = _source.Headers.ContentLength ?? 0;
            return _source.Headers.ContentLength.HasValue;
        }
        protected override Task<Stream> CreateContentReadStreamAsync() => GetStream(CancellationToken.None);
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken ct) => GetStream(ct);
        protected override Stream CreateContentReadStream(CancellationToken ct) => GetStream(ct).GetAwaiter().GetResult();
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) => SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context, CancellationToken ct)
        {
            var source = await GetStream(ct);
            await source.CopyToAsync(stream, BufferSize, ct);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Task<Stream> stream;
                lock (_gate)
                {
                    if (_disposed) { base.Dispose(disposing); return; }
                    _disposed = true;
                    stream = _stream;
                }
                try { _lifetime.Cancel(); } catch (ObjectDisposedException) { }
                if (stream?.IsCompletedSuccessfully == true) stream.Result.Dispose();
                _body.Finish(false, "response disposed before EOF (unread/partial content)");
                _source.Dispose();
                _lifetime.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private sealed class RecordingReadStream(Stream source, FullDiagnosticTrace.BodyCapture body, Action trailers) : Stream
    {
        private bool _eof;
        private int Record(int count, ReadOnlySpan<byte> bytes, bool actualRead)
        {
            if (count > 0) body.Append(bytes[..count]);
            else if (actualRead && !_eof)
            {
                _eof = true;
                body.Finish(true, "response EOF");
                // Дополнительные метаданные не должны менять успешный EOF потока загрузки.
                try { trailers(); } catch { }
            }
            return count;
        }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            try { return Record(source.Read(buffer), buffer, buffer.Length != 0); }
            catch (Exception error) { body.Finish(false, "response read failed", error); throw; }
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            try { return Record(await source.ReadAsync(buffer, ct), buffer.Span, buffer.Length != 0); }
            catch (Exception error) { body.Finish(false, "response read failed/cancelled", error); throw; }
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { body.Finish(false, "response stream disposed before EOF"); source.Dispose(); }
            base.Dispose(disposing);
        }
        public override bool CanRead => source.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class RecordingWriteStream(Stream destination, FullDiagnosticTrace.BodyCapture body) : Stream
    {
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer) { destination.Write(buffer); body.Append(buffer); }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            await destination.WriteAsync(buffer, ct);
            body.Append(buffer.Span);
        }
        public override void Flush() => destination.Flush();
        public override Task FlushAsync(CancellationToken ct) => destination.FlushAsync(ct);
        // Потоком транспорта владеет HttpClientHandler, не обёртка записи.
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => destination.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>Записанный префикс + единственный незавершённый read + оставшийся исходный поток. Повторного HTTP-запроса нет.</summary>
    private sealed class PrefixReplayStream(FileStream prefix, long prefixLength, Stream source, byte[] pendingBuffer, Task<int> pendingRead,
        Action<Exception> cleanupError) : Stream
    {
        private readonly long _prefixLength = prefixLength;
        private long _prefixRemaining = prefixLength;
        private Task<int> _pendingRead = pendingRead;
        private int _pendingOffset;
        private int _pendingCount;
        private bool _pendingResolved;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            if (_prefixRemaining > 0)
            {
                var count = RandomAccess.Read(prefix.SafeFileHandle, buffer[..(int)Math.Min(buffer.Length, _prefixRemaining)], _prefixLength - _prefixRemaining);
                if (count == 0) throw new IOException("Временный префикс диагностического ответа неожиданно закончился.");
                _prefixRemaining -= count;
                return count;
            }
            if (_pendingRead != null && !_pendingResolved)
            {
                _pendingCount = _pendingRead.GetAwaiter().GetResult();
                _pendingResolved = true;
            }
            if (_pendingOffset < _pendingCount)
            {
                var count = Math.Min(buffer.Length, _pendingCount - _pendingOffset);
                pendingBuffer.AsSpan(_pendingOffset, count).CopyTo(buffer);
                _pendingOffset += count;
                return count;
            }
            return source.Read(buffer);
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (buffer.IsEmpty) return 0;
            if (_prefixRemaining > 0)
            {
                var count = await RandomAccess.ReadAsync(prefix.SafeFileHandle, buffer[..(int)Math.Min(buffer.Length, _prefixRemaining)], _prefixLength - _prefixRemaining, ct);
                if (count == 0) throw new IOException("Временный префикс диагностического ответа неожиданно закончился.");
                _prefixRemaining -= count;
                return count;
            }
            if (_pendingRead != null && !_pendingResolved)
            {
                _pendingCount = await _pendingRead.WaitAsync(ct);
                _pendingResolved = true;
            }
            if (_pendingOffset < _pendingCount)
            {
                var count = Math.Min(buffer.Length, _pendingCount - _pendingOffset);
                pendingBuffer.AsMemory(_pendingOffset, count).CopyTo(buffer);
                _pendingOffset += count;
                return count;
            }
            return await source.ReadAsync(buffer, ct);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { prefix.Dispose(); } catch (Exception error) { cleanupError(error); }
                source.Dispose();
            }
            base.Dispose(disposing);
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
