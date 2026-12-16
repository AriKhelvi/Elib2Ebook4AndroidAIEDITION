using System.Net;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.DomainServices.Http;
using Elib2Ebook.DomainServices.Misc;
using Elib2Ebook.DomainServices.Misc.TempFolder;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elib2Ebook.DomainServices.Tests.Configs;

public class RequestTimeoutTests
{
    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    public async Task PrivateCaptureDoesNotReadStalledErrorBodyInsideHeadersBudget(int status)
    {
        var directory = Path.Combine(Path.GetTempPath(), "private-header-budget-" + Guid.NewGuid().ToString("N"));
        try
        {
            var clock = new Clock();
            using var body = new ControlledStream();
            using var trace = new FullDiagnosticTrace(directory);
            var calls = 0;
            using var client = Client(clock, (_, _) =>
            {
                calls++;
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StreamContent(body) });
            }, trace: trace);
            if (status == 429)
            {
                var error = await Assert.ThrowsAsync<SiteRequestLimitException>(() =>
                    client.GetAsync("https://phase.example/error", HttpCompletionOption.ResponseHeadersRead).WaitAsync(TimeSpan.FromSeconds(3)));
                Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
            }
            else
            {
                using var response = await client.GetAsync("https://phase.example/error", HttpCompletionOption.ResponseHeadersRead)
                    .WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal((HttpStatusCode)status, response.StatusCode);
            }
            Assert.Equal(1, calls);
            Assert.False(body.Entered.Task.IsCompleted);
            using var manifestStream = new FileStream(Path.Combine(directory, "manifest.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(manifestStream);
            var manifest = await reader.ReadToEndAsync();
            Assert.Contains("deferred: status preserved", manifest);
            Assert.Contains("state=partial", manifest);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void SeparateSettingsKeepLegacyFallbackAndRejectInvalidValues()
    {
        var options = new Options { Timeout = 120, HeadersTimeoutSeconds = 20, ReadIdleTimeoutSeconds = 90 };
        Assert.Equal(new(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(90)), RequestTimeoutSettings.FromOptions(options));
        options.HeadersTimeoutSeconds = double.NaN;
        options.ReadIdleTimeoutSeconds = null;
        Assert.Equal(new(TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(120)), RequestTimeoutSettings.FromOptions(options));
    }

    [Fact]
    public async Task HeaderTimeoutHasTypedStageAndDoesNotRetry()
    {
        var clock = new Clock();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var client = Client(clock, async (_, ct) =>
        {
            calls++; started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Response();
        });
        var pending = client.GetHtmlDocWithTriesAsync(new Uri("https://phase.example/chapter"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        clock.Advance(TimeSpan.FromSeconds(2));
        var error = await Assert.ThrowsAsync<RequestPhaseTimeoutException>(() => pending);
        Assert.Equal(RequestTimeoutPhase.ConnectionAndHeaders, error.Phase);
        Assert.Equal("phase.example", error.Host);
        Assert.IsType<TimeoutException>(error.InnerException);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task UserCancellationIsNotRewrittenAsHeaderTimeout()
    {
        var clock = new Clock();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        using var client = Client(clock, async (_, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Response();
        });
        var pending = client.GetAsync("https://phase.example/chapter", cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cancellation.Cancel();
        clock.Advance(TimeSpan.FromSeconds(2));
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.IsNotType<RequestPhaseTimeoutException>(error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueueAndRedirectWaitDoNotSpendHeadersBudget(bool redirect)
    {
        var clock = new Clock();
        var calls = 0;
        using var client = Client(clock, (request, _) =>
        {
            calls++;
            clock.Advance(TimeSpan.FromSeconds(1));
            var response = Response();
            if (redirect && calls == 1)
            {
                response.StatusCode = HttpStatusCode.Redirect;
                response.Headers.Location = new Uri("/next", UriKind.Relative);
            }
            else if (redirect) Assert.Null(request.Headers.Authorization);
            return Task.FromResult(response);
        }, delay: TimeSpan.FromSeconds(30));
        client.DefaultRequestHeaders.Authorization = new("Bearer", "synthetic-token");
        using var first = await client.GetAsync("https://phase.example/start");
        if (!redirect) { using var second = await client.GetAsync("https://phase.example/next"); }
        Assert.Equal(2, calls);
        Assert.Equal(TimeSpan.FromSeconds(31), clock.Elapsed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StalledBodyTimesOutForBufferedAndStreamingReads(bool buffered)
    {
        var clock = new Clock();
        using var body = new ControlledStream();
        using var client = Client(clock, (_, _) => Task.FromResult(Response(body)));
        Task pending;
        HttpResponseMessage response = null;
        if (buffered) pending = client.GetAsync("https://phase.example/body");
        else
        {
            response = await client.GetAsync("https://phase.example/body", HttpCompletionOption.ResponseHeadersRead);
            var stream = await response.Content.ReadAsStreamAsync();
            pending = stream.ReadAsync(new byte[16]).AsTask();
        }
        try
        {
            await body.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            clock.Advance(TimeSpan.FromSeconds(5));
            var error = await Assert.ThrowsAsync<RequestPhaseTimeoutException>(() => pending);
            Assert.Equal(RequestTimeoutPhase.ResponseBodyIdle, error.Phase);
            Assert.Equal(TimeSpan.FromSeconds(5), error.Timeout);
        }
        finally { response?.Dispose(); }
    }

    [Fact]
    public async Task SynchronousBodyReadAlsoUsesIdleBudget()
    {
        var clock = new Clock();
        using var body = new ControlledStream();
        using var client = Client(clock, (_, _) => Task.FromResult(Response(body)));
        using var response = await client.GetAsync("https://phase.example/body", HttpCompletionOption.ResponseHeadersRead);
        var stream = response.Content.ReadAsStream();
        var pending = Task.Run(() => stream.Read(new byte[8], 0, 8));
        await body.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        clock.Advance(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<RequestPhaseTimeoutException>(() => pending);
        Assert.Equal(RequestTimeoutPhase.ResponseBodyIdle, error.Phase);
    }

    [Fact]
    public async Task ProgressingLongAudioBodyHasNoTotalDeadlineAndRecordsBytes()
    {
        var clock = new Clock();
        var reads = 0;
        using var body = new ControlledStream((buffer, ct) =>
        {
            if (++reads > 8) return ValueTask.FromResult(0);
            clock.Advance(TimeSpan.FromSeconds(4));
            ct.ThrowIfCancellationRequested();
            buffer.Span[0] = (byte)reads;
            return ValueTask.FromResult(1);
        });
        var report = new OperationReport();
        using var activation = report.Activate();
        using var client = Client(clock, (_, _) => Task.FromResult(Response(body)));
        using var response = await client.GetAsync("https://phase.example/audio");
        Assert.Equal(Enumerable.Range(1, 8).Select(i => (byte)i), await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(TimeSpan.FromSeconds(32), clock.Elapsed);
        Assert.Contains(report.ExportLines(), line => line.Contains("\"Event\":\"body\"") && line.Contains("\"Bytes\":8"));
    }

    [Fact]
    public async Task BodyCancellationKeepsCancellationCategory()
    {
        var clock = new Clock();
        using var body = new ControlledStream();
        using var client = Client(clock, (_, _) => Task.FromResult(Response(body)));
        using var response = await client.GetAsync("https://phase.example/body", HttpCompletionOption.ResponseHeadersRead);
        var stream = await response.Content.ReadAsStreamAsync();
        using var cancellation = new CancellationTokenSource();
        var pending = stream.ReadAsync(new byte[8], cancellation.Token).AsTask();
        await body.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.IsNotType<RequestPhaseTimeoutException>(error);
    }

    [Fact]
    public void GetDefaultAndAdditionalClientUseSeparateBudgetsInsteadOfTotalTimeout()
    {
        using var config = BookGetterConfig.GetDefault(new Options { Timeout = 20 }, null, siteRequestPolicy: new SiteRequestPolicy());
        Assert.Equal(Timeout.InfiniteTimeSpan, config.Client.Timeout);
        Assert.Equal(Timeout.InfiniteTimeSpan, config.CreateAdditionalClient().Timeout);
    }

    [Theory]
    [InlineData(true, 60, 60, 35, 2, true)]   // Обложка в диагностике загружается дольше 30 с.
    [InlineData(false, 60, 60, 35, 2, false)] // Иллюстрации по-прежнему ограничены 30 с.
    [InlineData(false, 60, 60, 25, 2, true)]
    [InlineData(true, 240, 240, 45, 16, false)] // Общий предел обложки включает чтение тела.
    [InlineData(true, 10, 240, 11, 1, false)]
    [InlineData(true, 240, 10, 1, 11, false)]
    public async Task CoverAndIllustrationRespectTotalAndPhaseLimitsWithoutRetries(
        bool cover, int headersLimit, int idleLimit, int headersSeconds, int readSeconds, bool saved)
    {
        var options = new Options { HeadersTimeoutSeconds = headersLimit, ReadIdleTimeoutSeconds = idleLimit };
        var clock = new Clock();
        var calls = 0;
        var sent = false;
        using var body = new ControlledStream((buffer, ct) =>
        {
            if (sent) return ValueTask.FromResult(0);
            clock.Advance(TimeSpan.FromSeconds(readSeconds));
            ct.ThrowIfCancellationRequested();
            buffer.Span[0] = 137;
            sent = true;
            return ValueTask.FromResult(1);
        });
        var client = Client(clock, (_, ct) =>
        {
            calls++;
            clock.Advance(TimeSpan.FromSeconds(headersSeconds));
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Response(body));
        }, timeouts: RequestTimeoutSettings.FromOptions(options));
        using var getter = new ImageGetter(new BookGetterConfig(options, client, new CookieContainer(),
            TempFolderFactory.Create(null), NullLogger.Instance));

        using var result = await getter.Fetch(cover);

        Assert.Equal(saved, result != null);
        Assert.Equal(1, calls);
        if (saved) Assert.Equal(new byte[] { 137 }, result.Content);
    }

    private sealed class ImageGetter(BookGetterConfig config) : GetterBase(config)
    {
        protected override Uri SystemUrl => new("https://phase.example/");
        public Task<TempFile> Fetch(bool cover) => cover
            ? SaveImage(new Uri(SystemUrl, "cover.png"))
            : SaveIllustration(new Uri(SystemUrl, "illustration.png"));
        public override Task<Book> Get(Uri url) => throw new NotSupportedException();
    }

    private static HttpResponseMessage Response(Stream stream = null) => new(HttpStatusCode.OK)
        { Content = stream == null ? new StringContent("<p>Ответ</p>") : new StreamContent(stream) };
    private static HttpClient Client(Clock clock, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        TimeSpan delay = default, FullDiagnosticTrace trace = null, RequestTimeoutSettings timeouts = null)
    {
        Task Wait(TimeSpan wait, CancellationToken ct) { ct.ThrowIfCancellationRequested(); clock.Advance(wait); return Task.CompletedTask; }
        var policy = new SiteRequestPolicy(() => clock.Elapsed, Wait, clock.GetUtcNow);
        var pacer = new RequestPacer(() => delay, () => clock.Elapsed, Wait, policy);
        HttpMessageHandler transport = new Handler(send);
        if (trace != null) transport = new FullDiagnosticHandler(trace) { InnerHandler = transport };
        return new(new RequestPolicyHandler(pacer, null, transport,
            timeouts ?? new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)), clock)) { Timeout = Timeout.InfiniteTimeSpan };
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }
    private sealed class ControlledStream(Func<Memory<byte>, CancellationToken, ValueTask<int>> read = null) : Stream
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            if (read != null) return await read(buffer, ct);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Нужен async read с таймером");
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // Виртуальное время: нет ожиданий реальных 20–120 секунд и обращений к сайту.
    private sealed class Clock : TimeProvider
    {
        private readonly List<Timer> _timers = [];
        private readonly object _sync = new();
        private long _ticks;
        public TimeSpan Elapsed => TimeSpan.FromTicks(GetTimestamp());
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() { lock (_sync) return _ticks; }
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero) + Elapsed;
        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_sync)
            {
                var timer = new Timer(this, callback, state);
                _timers.Add(timer);
                timer.Change(dueTime, period);
                return timer;
            }
        }
        public void Advance(TimeSpan duration)
        {
            Timer[] due;
            lock (_sync)
            {
                _ticks += duration.Ticks;
                due = _timers.Where(timer => !timer.Disposed && timer.At <= _ticks).ToArray();
                foreach (var timer in due) timer.At = long.MaxValue;
            }
            foreach (var timer in due) timer.Fire();
        }
        private sealed class Timer(Clock clock, TimerCallback callback, object state) : ITimer
        {
            public long At = long.MaxValue;
            public bool Disposed;
            public void Fire() { if (!Disposed) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock._sync)
                {
                    if (Disposed) return false;
                    At = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : clock._ticks + dueTime.Ticks;
                    return true;
                }
            }
            public void Dispose() { lock (clock._sync) { Disposed = true; clock._timers.Remove(this); } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
