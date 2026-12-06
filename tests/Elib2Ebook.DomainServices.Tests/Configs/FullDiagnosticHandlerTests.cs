using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Elib2Ebook.DomainServices.Http;
using Elib2Ebook.DomainServices.Misc;

namespace Elib2Ebook.DomainServices.Tests.Configs;

public sealed class FullDiagnosticHandlerTests
{
    [Fact]
    public async Task RequestAndResponseBytesAndSecretHeadersArePreservedOnlyInPrivateSink()
    {
        using var folder = new TestFolder();
        using var trace = new FullDiagnosticTrace(folder.Path);
        var requestBytes = new byte[] { 0, 255, 1, 13, 10, 42 };
        var responseBytes = new byte[] { 255, 0, 9, 8, 7 };
        var cookies = new CookieContainer();
        cookies.Add(new Uri("https://fixture.invalid"), new Cookie("session", "private-jar", "/"));
        using var originalContent = new TrackedContent(requestBytes);
        originalContent.Headers.ContentType = new("application/private-fixture");
        originalContent.Headers.Add("X-Body-Secret", "private-content-header");
        var calls = 0;
        using var client = new HttpClient(new FullDiagnosticHandler(trace, cookies)
        {
            InnerHandler = new Transport(async (request, ct) =>
            {
                calls++;
                Assert.Equal("private-bearer", request.Headers.Authorization.Parameter);
                Assert.Equal("application/private-fixture", request.Content.Headers.ContentType.MediaType);
                Assert.Equal(requestBytes, await request.Content.ReadAsByteArrayAsync(ct));
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new StreamContent(new NonSeekableStream(responseBytes))
                };
                response.Headers.TryAddWithoutValidation("Set-Cookie", "private-response-cookie=secret; HttpOnly");
                response.Content.Headers.ContentType = new("application/octet-stream");
                return response;
            })
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://fixture.invalid/book?token=private-url") { Content = originalContent };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "private-bearer");
        request.Headers.TryAddWithoutValidation("Cookie", "manual=private-cookie");
        using var result = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        Assert.Same(originalContent, request.Content);
        Assert.False(originalContent.Disposed);
        Assert.Equal(responseBytes, await result.Content.ReadAsByteArrayAsync());
        Assert.Equal("application/octet-stream", result.Content.Headers.ContentType.MediaType);
        Assert.Equal(1, calls);
        Assert.Equal(requestBytes, File.ReadAllBytes(Assert.Single(Directory.GetFiles(folder.Path, "*.request.bin"))));
        Assert.Equal(responseBytes, File.ReadAllBytes(Assert.Single(Directory.GetFiles(folder.Path, "*.response.bin"))));
        var manifest = ReadSharedText(System.IO.Path.Combine(folder.Path, "manifest.log"));
        foreach (var secret in new[] { "private-url", "private-bearer", "manual=private-cookie", "private-jar", "private-content-header", "private-response-cookie" })
            Assert.Contains(secret, manifest);
        Assert.Contains("state=complete", manifest);
        Assert.False(trace.HasErrors);
    }

    [Fact]
    public async Task SuccessfulResponseIsNotReadAheadAndPartialDisposalIsExplicit()
    {
        using var folder = new TestFolder();
        using var trace = new FullDiagnosticTrace(folder.Path);
        var source = new NonSeekableStream(Encoding.UTF8.GetBytes("abcdef"));
        using var client = Client(trace, HttpStatusCode.OK, source);
        var response = await client.GetAsync("https://fixture.invalid/", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(0, source.ReadCalls);
        var stream = await response.Content.ReadAsStreamAsync();
        var buffer = new byte[3];
        Assert.Equal(3, await stream.ReadAsync(buffer));
        response.Dispose();

        Assert.True(source.Disposed);
        Assert.Equal("abc", Encoding.UTF8.GetString(File.ReadAllBytes(Assert.Single(Directory.GetFiles(folder.Path, "*.response.bin")))));
        var manifest = ReadSharedText(System.IO.Path.Combine(folder.Path, "manifest.log"));
        Assert.Contains("state=partial", manifest);
        Assert.Contains("observed_bytes=3", manifest);
    }

    [Fact]
    public async Task ForbiddenBodyIsCapturedWithoutCallerReadAndStillAvailableUnchanged()
    {
        using var folder = new TestFolder();
        using var trace = new FullDiagnosticTrace(folder.Path);
        var bytes = Encoding.UTF8.GetBytes("<html>private challenge: токен</html>");
        using var client = Client(trace, HttpStatusCode.Forbidden, new NonSeekableStream(bytes));
        using var response = await client.GetAsync("https://fixture.invalid/", HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var file = Assert.Single(Directory.GetFiles(folder.Path, "*.response.bin"));
        Assert.Equal(bytes, File.ReadAllBytes(file));
        Assert.Contains("state=complete", ReadSharedText(System.IO.Path.Combine(folder.Path, "manifest.log")));
        Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(bytes, File.ReadAllBytes(file)); // Replay не записывает те же байты повторно.
    }

    [Fact]
    public async Task CancellationDuringErrorPrefetchClosesStreamAndRecordsPartialException()
    {
        using var folder = new TestFolder();
        using var trace = new FullDiagnosticTrace(folder.Path);
        var source = new DelayedSecondReadStream();
        using var client = Client(trace, HttpStatusCode.TooManyRequests, source);
        using var cancel = new CancellationTokenSource();
        var sending = client.GetAsync("https://fixture.invalid/", HttpCompletionOption.ResponseHeadersRead, cancel.Token);
        await source.Pending.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(source.Disposed);
        Assert.Contains("state=partial", ReadSharedText(System.IO.Path.Combine(folder.Path, "manifest.log")));
    }

    [Fact]
    public async Task ErrorPrefetchBudgetPreservesPrefixAndPendingReadWithoutDuplicatingBytes()
    {
        using var folder = new TestFolder();
        using var trace = new FullDiagnosticTrace(folder.Path);
        var source = new DelayedSecondReadStream();
        using var client = Client(trace, HttpStatusCode.Unauthorized, source);
        // Реальный бюджет 10s: один тест проверяет, что остановка ожидания не отменяет исходное чтение.
        using var response = await client.GetAsync("https://fixture.invalid/", HttpCompletionOption.ResponseHeadersRead)
            .WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.False(source.Disposed);
        source.Release.TrySetResult();
        Assert.Equal("first-second", await response.Content.ReadAsStringAsync().WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal("first-second", File.ReadAllText(Assert.Single(Directory.GetFiles(folder.Path, "*.response.bin"))));
        Assert.Contains("pending read preserved", ReadSharedText(System.IO.Path.Combine(folder.Path, "manifest.log")));
    }

    [Fact]
    public async Task StoppingTraceClosesCapturedFilesButDoesNotStopTheResponse()
    {
        using var folder = new TestFolder();
        var trace = new FullDiagnosticTrace(folder.Path);
        using var client = Client(trace, HttpStatusCode.OK, new NonSeekableStream(Encoding.UTF8.GetBytes("abcdef")));
        using var response = await client.GetAsync("https://fixture.invalid/", HttpCompletionOption.ResponseHeadersRead);
        var stream = await response.Content.ReadAsStreamAsync();
        var first = new byte[3];
        Assert.Equal(3, await stream.ReadAsync(first));
        trace.Dispose();
        foreach (var file in Directory.GetFiles(folder.Path))
            using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        using var remaining = new MemoryStream();
        await stream.CopyToAsync(remaining);
        Assert.Equal("def", Encoding.UTF8.GetString(remaining.ToArray()));
        trace.Write("ignored", "must-not-be-written");
        Assert.DoesNotContain("must-not-be-written", ReadSharedText(System.IO.Path.Combine(folder.Path, "manifest.log")));
        Assert.Equal("abc", File.ReadAllText(Assert.Single(Directory.GetFiles(folder.Path, "*.response.bin"))));
    }

    [Fact]
    public async Task InactiveAndFailedSinkDoNotWrapContentOrChangeTransportResult()
    {
        using var folder = new TestFolder();
        var occupied = System.IO.Path.Combine(folder.Path, "not-a-directory");
        File.WriteAllText(occupied, "existing");
        using var trace = new FullDiagnosticTrace(occupied);
        Assert.True(trace.HasErrors);
        using var content = new ByteArrayContent([1, 2, 3]);
        var expected = new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = content };
        using var client = new HttpClient(new FullDiagnosticHandler(trace)
        {
            InnerHandler = new Transport((_, _) => Task.FromResult(expected))
        });
        using var actual = await client.GetAsync("https://fixture.invalid/", HttpCompletionOption.ResponseHeadersRead);
        Assert.Same(expected, actual);
        Assert.Same(content, actual.Content);
        Assert.Equal(new byte[] { 1, 2, 3 }, await actual.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task LargeErrorResponseUsesBoundedReadBuffersAndReplayDoesNotRecaptureIt()
    {
        using var folder = new TestFolder();
        using var trace = new FullDiagnosticTrace(folder.Path);
        const int length = 5 * 1024 * 1024;
        var source = new GeneratedStream(length);
        using var client = Client(trace, HttpStatusCode.ServiceUnavailable, source);
        using var response = await client.GetAsync("https://fixture.invalid/", HttpCompletionOption.ResponseHeadersRead);
        Assert.InRange(source.LargestRead, 1, 64 * 1024);
        var file = Assert.Single(Directory.GetFiles(folder.Path, "*.response.bin"));
        Assert.Equal(length, new FileInfo(file).Length);
        await response.Content.CopyToAsync(Stream.Null);
        Assert.Equal(length, new FileInfo(file).Length);
    }

    [Fact]
    public async Task TransportExceptionIsRecordedVerbatimAndRethrownUnchanged()
    {
        using var folder = new TestFolder();
        using var trace = new FullDiagnosticTrace(folder.Path);
        var expected = new IOException("private-network-detail", new InvalidOperationException("private-inner-detail"));
        using var client = new HttpClient(new FullDiagnosticHandler(trace)
        {
            InnerHandler = new Transport((_, _) => ThrowTransportErrorAsync(expected))
        });
        var actual = await Assert.ThrowsAsync<IOException>(() => client.GetAsync("https://fixture.invalid/", HttpCompletionOption.ResponseHeadersRead));
        Assert.Same(expected, actual);
        var manifest = ReadSharedText(System.IO.Path.Combine(folder.Path, "manifest.log"));
        // Повторный throw добавляет кадры caller уже после записи; проверяем исходные подробности и место сбоя.
        Assert.Contains(typeof(IOException).FullName + ": " + expected.Message, manifest);
        Assert.Contains(typeof(InvalidOperationException).FullName + ": " + expected.InnerException.Message, manifest);
        Assert.Contains(nameof(ThrowTransportErrorAsync), manifest);
    }

    private static async Task<HttpResponseMessage> ThrowTransportErrorAsync(Exception error)
    {
        await Task.Yield();
        throw error;
    }

    [Fact]
    public async Task ConcurrentTextWritesAreNotInterleavedAndDisposedTraceIsInert()
    {
        using var folder = new TestFolder();
        var trace = new FullDiagnosticTrace(folder.Path);
        await Task.WhenAll(Enumerable.Range(0, 100).Select(i => Task.Run(() => trace.Write("parallel", "record-" + i + "-end"))));
        trace.Dispose();
        var manifest = ReadSharedText(System.IO.Path.Combine(folder.Path, "manifest.log"));
        foreach (var i in Enumerable.Range(0, 100)) Assert.Contains("record-" + i + "-end", manifest);
        trace.Dispose();
        trace.Write("late", "ignored");
        Assert.Equal(manifest, ReadSharedText(System.IO.Path.Combine(folder.Path, "manifest.log")));
    }

    private static string ReadSharedText(string path)
    {
        // Writer открыт до остановки trace; в Windows читатель тоже должен разрешить ему запись.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static HttpClient Client(FullDiagnosticTrace trace, HttpStatusCode status, Stream stream) => new(new FullDiagnosticHandler(trace)
    {
        InnerHandler = new Transport((request, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            RequestMessage = request,
            Content = new StreamContent(stream)
        }))
    });

    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    private sealed class TrackedContent(byte[] bytes) : ByteArrayContent(bytes)
    {
        public bool Disposed;
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }

    private sealed class TestFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "e2e-full-trace-tests-" + Guid.NewGuid().ToString("N"));
        public TestFolder() => Directory.CreateDirectory(Path);
        public void Dispose() { Directory.Delete(Path, true); }
    }

    private class NonSeekableStream(byte[] bytes) : Stream
    {
        private int _position;
        public int ReadCalls;
        public bool Disposed;
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            ReadCalls++;
            var count = Math.Min(buffer.Length, bytes.Length - _position);
            bytes.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        { ct.ThrowIfCancellationRequested(); return ValueTask.FromResult(Read(buffer.Span)); }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
        public override bool CanRead => !Disposed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class DelayedSecondReadStream() : NonSeekableStream([])
    {
        private int _reads;
        public TaskCompletionSource Pending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var read = Interlocked.Increment(ref _reads);
            if (read > 2) return 0;
            if (read == 2) { Pending.TrySetResult(); await Release.Task.WaitAsync(ct); }
            var bytes = Encoding.UTF8.GetBytes(read == 1 ? "first-" : "second");
            bytes.AsMemory().CopyTo(buffer);
            return bytes.Length;
        }
    }

    private sealed class GeneratedStream(int length) : NonSeekableStream([])
    {
        private int _remaining = length;
        public int LargestRead;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            LargestRead = Math.Max(LargestRead, buffer.Length);
            var count = Math.Min(buffer.Length, _remaining);
            buffer.Span[..count].Fill(42);
            _remaining -= count;
            return ValueTask.FromResult(count);
        }
    }
}
