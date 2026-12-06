using System.Net;
using Elib2Ebook.DomainServices.Misc;

namespace Elib2Ebook.DomainServices.Configs;

/// <summary>Потоковое тело: новый бюджет на каждое чтение, без общего лимита длительности файла.</summary>
internal sealed class ResponseIdleTimeoutContent : HttpContent
{
    private readonly HttpContent _source;
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _time;
    private readonly Uri _uri;
    private readonly OperationReport _report;
    private readonly long _requestId;
    private Stream _stream;

    public ResponseIdleTimeoutContent(HttpContent source, TimeSpan timeout, TimeProvider time, Uri uri,
        OperationReport report, long requestId)
    {
        _source = source; _timeout = timeout; _time = time; _uri = uri; _report = report; _requestId = requestId;
        foreach (var header in source.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
    }

    private async Task<Stream> GetStream(CancellationToken ct)
    {
        if (_stream != null) return _stream;
        using var deadline = new RequestDeadline(_timeout, _time, ct);
        try
        {
            var source = await _source.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            return _stream = new IdleStream(source, _timeout, _time, _uri, _report, _requestId);
        }
        catch (OperationCanceledException error) when (deadline.Expired && !ct.IsCancellationRequested)
        {
            var failure = new RequestPhaseTimeoutException(RequestTimeoutPhase.ResponseBodyIdle, _timeout, _uri, error);
            _report?.RequestFailed(_requestId, failure);
            throw failure;
        }
    }

    protected override Task<Stream> CreateContentReadStreamAsync() => GetStream(CancellationToken.None);
    protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken ct) => GetStream(ct);
    protected override Stream CreateContentReadStream(CancellationToken ct) => GetStream(ct).GetAwaiter().GetResult();
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext context)
        => SerializeToStreamAsync(stream, context, CancellationToken.None);
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context, CancellationToken ct)
        => await (await GetStream(ct).ConfigureAwait(false)).CopyToAsync(stream, ct).ConfigureAwait(false);
    protected override bool TryComputeLength(out long length)
    {
        length = _source.Headers.ContentLength ?? 0;
        return _source.Headers.ContentLength.HasValue;
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) { _stream?.Dispose(); _source.Dispose(); }
        base.Dispose(disposing);
    }

    private sealed class IdleStream(Stream source, TimeSpan timeout, TimeProvider time, Uri uri,
        OperationReport report, long requestId) : Stream
    {
        private long _bytes;
        private bool _finished;
        public override bool CanRead => source.CanRead;
        public override bool CanSeek => source.CanSeek;
        public override bool CanWrite => false;
        public override long Length => source.Length;
        public override long Position { get => source.Position; set => source.Position = value; }
        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override int Read(Span<byte> buffer)
        {
            var bytes = System.Buffers.ArrayPool<byte>.Shared.Rent(buffer.Length);
            try { var count = Read(bytes, 0, buffer.Length); bytes.AsSpan(0, count).CopyTo(buffer); return count; }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(bytes); }
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            using var deadline = new RequestDeadline(timeout, time, ct);
            try
            {
                var count = await source.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
                _bytes += count;
                if (count == 0 && buffer.Length != 0 && !_finished) { _finished = true; report?.BodyFinished(requestId, _bytes); }
                return count;
            }
            catch (OperationCanceledException error) when (deadline.Expired && !ct.IsCancellationRequested)
            {
                var failure = new RequestPhaseTimeoutException(RequestTimeoutPhase.ResponseBodyIdle, timeout, uri, error);
                report?.RequestFailed(requestId, failure);
                throw failure;
            }
            catch (Exception error) { report?.RequestFailed(requestId, error, ct.IsCancellationRequested); throw; }
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => source.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) source.Dispose(); base.Dispose(disposing); }
    }
}
