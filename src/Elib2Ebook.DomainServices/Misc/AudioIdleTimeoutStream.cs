namespace Elib2Ebook.DomainServices.Misc;

/// <summary>Каждый прочитанный блок обновляет таймаут; длительная, но продвигающаяся дорожка не обрывается.</summary>
internal sealed class AudioIdleTimeoutStream(Stream source, TimeSpan timeout) : Stream
{
    public override bool CanRead => source.CanRead;
    public override bool CanSeek => source.CanSeek;
    public override bool CanWrite => false;
    public override long Length => source.Length;
    public override long Position { get => source.Position; set => source.Position = value; }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout != Timeout.InfiniteTimeSpan) idle.CancelAfter(timeout);
        try { return await source.ReadAsync(buffer, idle.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && idle.IsCancellationRequested)
        {
            throw new TimeoutException("Аудиосервер перестал передавать данные за отведённое время. Неполный аудиотрек удалён.");
        }
    }
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => source.Read(buffer, offset, count);
    public override long Seek(long offset, SeekOrigin origin) => source.Seek(offset, origin);
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    // Владельцем исходного HTTP-потока остаётся SaveAsync.
}
