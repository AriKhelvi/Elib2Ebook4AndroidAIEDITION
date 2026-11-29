using System.Net;
using System.Net.Http.Headers;
using Elib2Ebook.DomainServices.Misc;
using Elib2Ebook.ExternalServices.BooksYandex.Getters;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class AudioTrackDownloadTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "e2e-audio-recovery-" + Guid.NewGuid().ToString("N"));
    private static readonly Uri Source = new("https://audio.example/track.m4a?signature=private-signed-url");
    private static readonly byte[] Audio = [0, 0, 0, 24, 102, 116, 121, 112, 77, 52, 65, 32, 0, 0, 0, 0,
        11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26];
    private static readonly DateTimeOffset Modified = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task InterruptedBodyResumesOnlyConfirmedRemainder(bool cleanEof, bool lastModified)
    {
        var calls = 0;
        var logger = new CaptureLogger();
        using var client = Client(request =>
        {
            Assert.Equal("identity", Assert.Single(request.Headers.AcceptEncoding).Value);
            if (++calls == 1)
            {
                Assert.Null(request.Headers.Range);
                return Full(new BrokenStream(Audio[..8], cleanEof), Audio.Length, lastModified ? null : "\"same\"", lastModified);
            }
            AssertResume(request, 8, lastModified);
            return Partial(Audio[8..], 8, Audio.Length, lastModified ? null : "\"same\"", lastModified);
        });
        using var file = await Download(client, logger: logger);
        Assert.Equal(Audio, await File.ReadAllBytesAsync(file.FilePath));
        Assert.Equal(2, calls);
        Assert.Contains(logger.Lines, text => text.Contains("попытка 2/3"));
        Assert.Contains(logger.Lines, text => text.Contains("32 из 32"));
        Assert.DoesNotContain("private", string.Join('\n', logger.Lines));
        Assert.DoesNotContain("https://", string.Join('\n', logger.Lines));
        Assert.DoesNotContain(logger.Levels, level => level >= LogLevel.Warning);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("W/\"weak\"")]
    public async Task MissingOrWeakValidatorRestartsInsteadOfAppending(string etag)
    {
        var calls = 0;
        using var client = Client(request =>
        {
            Assert.Null(request.Headers.Range);
            Assert.Null(request.Headers.IfRange);
            return ++calls == 1 ? Full(new BrokenStream(Audio[..8]), Audio.Length, etag) : Full(new MemoryStream(Audio), Audio.Length);
        });
        using var file = await Download(client);
        Assert.Equal(Audio, await File.ReadAllBytesAsync(file.FilePath));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task IgnoredRange200ReplacesPartialFileAndCanAcceptAChangedCompleteEntity()
    {
        var replacement = Audio.Concat(new byte[16]).ToArray();
        replacement[15] = 98;
        var calls = 0;
        using var client = Client(request =>
        {
            if (++calls == 1) return Full(new BrokenStream(Audio[..20]), Audio.Length, "\"same\"");
            AssertResume(request, 20);
            return Full(new MemoryStream(replacement), replacement.Length, "\"replacement\"");
        });
        using var file = await Download(client);
        Assert.Equal(replacement, await File.ReadAllBytesAsync(file.FilePath));
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("start")]
    [InlineData("end")]
    [InlineData("total")]
    [InlineData("etag-changed")]
    [InlineData("etag-missing")]
    [InlineData("etag-weak")]
    [InlineData("content-length")]
    public async Task Invalid206OrChangedEntityIsNeverSplicedOrRetried(string problem)
    {
        var calls = 0;
        using var client = Client(_ =>
        {
            if (++calls == 1) return Full(new BrokenStream(Audio[..8]), Audio.Length, "\"same\"");
            var response = Partial(Audio[8..], 8, Audio.Length);
            switch (problem)
            {
                case "start": response.Content.Headers.ContentRange = new(9, 31, 32); break;
                case "end": response.Content.Headers.ContentRange = new(8, 30, 32); break;
                case "total": response.Content.Headers.ContentRange = new(8, 32, 33); break;
                case "etag-changed": response.Headers.ETag = new("\"changed\""); break;
                case "etag-missing": response.Headers.ETag = null; break;
                case "etag-weak": response.Headers.ETag = new("\"same\"", true); break;
                case "content-length": response.Content.Headers.ContentLength = 23; break;
            }
            return response;
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Download(client));
        Assert.Equal(2, calls);
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task ChangedLastModifiedCannotConfirmContinuation()
    {
        var calls = 0;
        using var client = Client(_ =>
        {
            if (++calls == 1) return Full(new BrokenStream(Audio[..8]), Audio.Length, null, true);
            var response = Partial(Audio[8..], 8, Audio.Length, null, true);
            response.Content.Headers.LastModified = Modified.AddDays(1);
            return response;
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Download(client));
        Assert.Equal(2, calls);
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Theory]
    [InlineData("weak-tag")]
    [InlineData("no-date")]
    [InlineData("date-too-close")]
    public async Task UnreliableLastModifiedRestartsTheFile(string problem)
    {
        var calls = 0;
        using var client = Client(request =>
        {
            Assert.Null(request.Headers.Range);
            Assert.Null(request.Headers.IfRange);
            if (++calls != 1) return Full(new MemoryStream(Audio), Audio.Length);
            var response = Full(new BrokenStream(Audio[..8]), Audio.Length, null, true);
            if (problem == "weak-tag") response.Headers.ETag = new("\"same\"", true);
            if (problem == "no-date") response.Headers.Date = null;
            if (problem == "date-too-close") response.Headers.Date = Modified;
            return response;
        });
        using var file = await Download(client);
        Assert.Equal(Audio, await File.ReadAllBytesAsync(file.FilePath));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task SameEtagOnDifferentRedirectResourceCannotConfirmContinuation()
    {
        var calls = 0;
        using var client = Client(_ =>
        {
            if (++calls == 1) return Full(new BrokenStream(Audio[..8]), Audio.Length, "\"same\"");
            var response = Partial(Audio[8..], 8, Audio.Length);
            response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://other.example/track.m4a?secret=private-redirect");
            return response;
        });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Download(client));
        Assert.Equal(2, calls);
        Assert.DoesNotContain("private", error.ToString());
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task ChunkedBodyWithMoreDataAfterExpectedLengthIsNotAcceptedAsCompleteFile()
    {
        var calls = 0;
        using var client = Client(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StreamContent(new SplitStream(Audio.Concat(new byte[] { 99 }).ToArray(), Audio.Length)) };
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AudioFiles.DownloadAsync(client, Source, _root, "audio.m4a", expectedBytes: Audio.Length));
        Assert.Equal(1, calls);
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task Unsolicited206IsNotAcceptedAsWholeTrack()
    {
        var calls = 0;
        using var client = Client(_ => { calls++; return Partial(Audio, 0, Audio.Length); });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Download(client));
        Assert.Equal(1, calls);
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    public async Task AccessFailuresDuringContinuationDoNotRetryOrLeavePartialFile(int status)
    {
        var calls = 0;
        using var client = Client(_ => ++calls == 1 ? Full(new BrokenStream(Audio[..8]), Audio.Length, "\"same\"")
            : new HttpResponseMessage((HttpStatusCode)status));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => Download(client));
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Equal(2, calls);
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task RepeatedTransportFailureHasThreeTotalAttemptsAndNoSecretInErrorOrLog()
    {
        var calls = 0;
        var logger = new CaptureLogger();
        using var client = Client(_ => { calls++; return Full(new BrokenStream(Audio[..8]), Audio.Length); });
        var error = await Assert.ThrowsAsync<IOException>(() => Download(client, logger: logger));
        Assert.Equal(3, calls);
        Assert.Contains("3 попыток", error.Message);
        Assert.DoesNotContain("private", error.ToString());
        Assert.DoesNotContain("private", string.Join('\n', logger.Lines));
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task SecondInterruptionContinuesFromNewOffsetOnFinalAllowedAttempt()
    {
        var calls = 0;
        using var client = Client(request =>
        {
            if (++calls == 1) return Full(new BrokenStream(Audio[..8]), Audio.Length, "\"same\"");
            AssertResume(request, calls == 2 ? 8 : 16);
            if (calls == 3) return Partial(Audio[16..], 16, Audio.Length);
            var response = Full(new BrokenStream(Audio[8..16]), Audio.Length - 8, "\"same\"");
            response.StatusCode = HttpStatusCode.PartialContent;
            response.Content.Headers.ContentRange = new(8, Audio.Length - 1, Audio.Length);
            return response;
        });
        using var file = await Download(client);
        Assert.Equal(3, calls);
        Assert.Equal(Audio, await File.ReadAllBytesAsync(file.FilePath));
    }

    [Fact]
    public async Task NetworkFailureBeforeHeadersIsBoundedAndDoesNotExposeSignedUrl()
    {
        var calls = 0;
        using var client = Client(_ => { calls++; throw new HttpRequestException("Failed: " + Source); });
        var error = await Assert.ThrowsAsync<IOException>(() => Download(client));
        Assert.Equal(3, calls);
        Assert.DoesNotContain("private", error.ToString());
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task BodyIdleTimeoutCanResumeWithoutTimingOutTheWholeTrack()
    {
        var calls = 0;
        using var client = Client(request =>
        {
            if (++calls == 1) return Full(new StalledStream(Audio[..8]), Audio.Length, "\"same\"");
            AssertResume(request, 8);
            return Partial(Audio[8..], 8, Audio.Length);
        });
        using var file = await Download(client, timeout: TimeSpan.FromMilliseconds(30)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(Audio, await File.ReadAllBytesAsync(file.FilePath));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task UserCancellationDuringBodyDeletesPartialAndNeverRetries()
    {
        using var cancellation = new CancellationTokenSource();
        var stalled = new StalledStream(Audio[..8]);
        var calls = 0;
        using var client = Client(_ => { calls++; return Full(stalled, Audio.Length, "\"same\""); });
        var downloading = Download(client, cancellation.Token);
        await stalled.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloading.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, calls);
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task FileWriteFailureDoesNotRetryHttpRequest()
    {
        var calls = 0;
        using var client = Client(_ =>
        {
            calls++;
            Directory.CreateDirectory(Path.Combine(_root, "audio.m4a"));
            return Full(new MemoryStream(Audio), Audio.Length);
        });
        var error = await Record.ExceptionAsync(() => Download(client));
        Assert.True(error is IOException or UnauthorizedAccessException, error?.GetType().Name);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task CompleteEarlierYandexTrackIsNotDownloadedAgainWhenSecondTrackRecovers()
    {
        var firstCalls = 0;
        var secondCalls = 0;
        using var handler = new AfAuditSupport.Handler(request => request.RequestUri.AbsolutePath switch
        {
            "/api/v5/audiobooks/audio" => AfAuditSupport.Json(new { audiobook = new { uuid = "audio", title = "Книга" } }),
            "/api/v5/audiobooks/audio/playlists.json" => AfAuditSupport.Json(new { tracks = new[]
            {
                new { offline = new { max_bit_rate = new { url = "https://audio.example/1.m4a" } } },
                new { offline = new { max_bit_rate = new { url = "https://audio.example/2.m4a" } } }
            } }),
            "/1.m4a" => First(),
            "/2.m4a" => Second(request),
            _ => throw new InvalidOperationException("Лишний запрос")
        });
        using var config = AfAuditSupport.Config(handler);
        using var getter = new BooksYandexBooksGetter(config);
        using var book = await getter.Get(new Uri("https://books.yandex.ru/audiobooks/audio"));
        Assert.Equal(1, firstCalls);
        Assert.Equal(2, secondCalls);
        Assert.Equal(2, book.AudioTracks.Count);
        Assert.All(book.AudioTracks, track => Assert.Equal(Audio, File.ReadAllBytes(track.File.FilePath)));

        HttpResponseMessage First() { firstCalls++; return Full(new MemoryStream(Audio), Audio.Length); }
        HttpResponseMessage Second(HttpRequestMessage request)
        {
            if (++secondCalls == 1) return Full(new BrokenStream(Audio[..8]), Audio.Length, "\"same\"");
            AssertResume(request, 8);
            return Partial(Audio[8..], 8, Audio.Length);
        }
    }

    private Task<Elib2Ebook.Domain.Common.TempFile> Download(HttpClient client, CancellationToken ct = default,
        TimeSpan? timeout = null, CaptureLogger logger = null)
        => AudioFiles.DownloadAsync(client, Source, _root, "audio.m4a", ct, timeout, logger: logger);

    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> send) => new(new ResponseHandler(send));

    private static HttpResponseMessage Full(Stream source, long length, string etag = null, bool lastModified = false)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(source) };
        response.Content.Headers.ContentLength = length;
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mp4");
        if (etag != null) response.Headers.ETag = EntityTagHeaderValue.Parse(etag);
        if (lastModified)
        {
            response.Content.Headers.LastModified = Modified;
            response.Headers.Date = Modified.AddHours(1);
        }
        return response;
    }

    private static HttpResponseMessage Partial(byte[] content, int start, int total, string etag = "\"same\"", bool lastModified = false)
    {
        var response = Full(new MemoryStream(content), content.Length, etag, lastModified);
        response.StatusCode = HttpStatusCode.PartialContent;
        response.Content.Headers.ContentRange = new(start, total - 1, total);
        return response;
    }

    private static void AssertResume(HttpRequestMessage request, int start, bool lastModified = false)
    {
        Assert.Equal("bytes", request.Headers.Range.Unit);
        var range = Assert.Single(request.Headers.Range.Ranges);
        Assert.Equal(start, range.From);
        Assert.Null(range.To);
        if (lastModified) Assert.Equal(Modified, request.Headers.IfRange.Date);
        else Assert.Equal("\"same\"", request.Headers.IfRange.EntityTag.Tag);
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private sealed class ResponseHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = send(request);
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }

    private sealed class SplitStream(byte[] bytes, int split) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Read(buffer.Span[..Math.Min(buffer.Length, split)]));
    }

    private sealed class BrokenStream(byte[] prefix, bool cleanEof = false) : MemoryStream(prefix)
    {
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Position < Length) return ValueTask.FromResult(Read(buffer.Span));
            if (cleanEof) return ValueTask.FromResult(0);
            throw new IOException("Received an unexpected EOF: " + Source);
        }
    }

    private sealed class StalledStream(byte[] prefix) : MemoryStream(prefix)
    {
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanSeek => false;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length) return Read(buffer.Span);
            Waiting.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class CaptureLogger : ILogger
    {
        public List<string> Lines { get; } = [];
        public List<LogLevel> Levels { get; } = [];
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            Lines.Add(formatter(state, exception));
            Levels.Add(level);
        }
    }
}
