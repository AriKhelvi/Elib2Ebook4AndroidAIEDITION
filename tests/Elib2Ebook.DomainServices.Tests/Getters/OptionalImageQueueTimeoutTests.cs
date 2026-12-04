using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class OptionalImageQueueTimeoutTests
{
    private static readonly byte[] ImageBytes = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ParallelImagesSurviveLocalQueueLongerThanClientTimeoutAndPreserveTransportState()
    {
        await using var server = new ImageServer();
        var logger = new CaptureLogger();
        using var config = Config(logger, 0.35);
        config.Client.BaseAddress = server.Origin;
        config.Client.DefaultRequestHeaders.Authorization = new("Bearer", "synthetic-account");
        config.Client.DefaultRequestHeaders.Referrer = new Uri(server.Origin, "book/123");
        config.Client.DefaultRequestHeaders.UserAgent.ParseAdd("E2E-queue-test");
        config.CookieContainer.Add(server.Origin, new Cookie("sid", "synthetic-cookie", "/"));
        using var getter = new ImageGetter(config, server.Origin, relativeRequest: true);
        // API и картинки должны использовать одну очередь, даже если HttpClient у них разные.
        using var initial = await config.Client.GetAsync(new Uri(server.Origin, "metadata"));
        var started = Stopwatch.GetTimestamp();

        var images = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(i => getter.Image(new Uri(server.Origin, $"image-{i}.png")))).WaitAsync(Deadline);

        try
        {
            Assert.True(Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(config.Options.Timeout));
            Assert.All(images, image => { Assert.NotNull(image); Assert.Equal(ImageBytes, image.Content); });
            Assert.Equal(Timeout.InfiniteTimeSpan, config.Client.Timeout);
            Assert.Empty(logger.Warnings);
            var requests = server.Requests.ToArray();
            Assert.Equal(6, requests.Length);
            Assert.All(requests.Skip(1), request =>
            {
                Assert.Equal("Bearer synthetic-account", request.Headers["Authorization"]);
                Assert.Equal("E2E-queue-test", request.Headers["User-Agent"]);
                Assert.Equal(new Uri(server.Origin, "book/123").AbsoluteUri, request.Headers["Referer"]);
                Assert.Contains("sid=synthetic-cookie", request.Headers["Cookie"]);
            });
            for (var i = 1; i < requests.Length; i++)
                Assert.True(Stopwatch.GetElapsedTime(requests[i - 1].At, requests[i].At) >= TimeSpan.FromMilliseconds(250));
        }
        finally { foreach (var image in images) image?.Dispose(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UserTimeoutStillLimitsNetworkHeadersAndBody(bool body)
    {
        await using var server = new ImageServer(body ? ResponseMode.StallBody : ResponseMode.StallHeaders);
        var logger = new CaptureLogger();
        using var config = Config(logger);
        using var getter = new ImageGetter(config, server.Origin);
        var started = Stopwatch.GetTimestamp();

        var image = await getter.Image(new Uri(server.Origin, "stalled.png")).WaitAsync(Deadline);

        Assert.Null(image);
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5));
        Assert.Single(server.Requests);
        Assert.Single(logger.Warnings);
        Assert.Empty(Directory.EnumerateFiles(config.TempFolder.Path));
        Assert.False(config.CancellationToken.IsCancellationRequested);
    }

    [Fact]
    public async Task UserCancellationStopsQueuedImagesWithoutSendingOrSkippingThem()
    {
        await using var server = new ImageServer();
        var logger = new CaptureLogger();
        using var config = Config(logger, 2);
        using var cancellation = new CancellationTokenSource();
        config.CancellationToken = cancellation.Token;
        using var getter = new ImageGetter(config, server.Origin);
        using var initial = await getter.Image(new Uri(server.Origin, "initial.png"));
        var pending = Enumerable.Range(0, 5).Select(i => getter.Image(new Uri(server.Origin, $"queued-{i}.png"))).ToArray();

        cancellation.Cancel();

        foreach (var task in pending)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(Deadline));
        Assert.Single(server.Requests);
        Assert.Empty(logger.Warnings);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    public async Task AccessFailuresAreNotRetriedByTheImageClient(int status)
    {
        await using var server = new ImageServer(status: status);
        var logger = new CaptureLogger();
        using var config = Config(logger);
        using var getter = new ImageGetter(config, server.Origin);
        var pending = getter.Image(new Uri(server.Origin, "denied.png"));

        if (status == 429)
            Assert.Equal(HttpStatusCode.TooManyRequests,
                (await Assert.ThrowsAsync<SiteRequestLimitException>(() => pending.WaitAsync(Deadline))).StatusCode);
        else
            Assert.Null(await pending.WaitAsync(Deadline));
        Assert.Single(server.Requests);
    }

    private static BookGetterConfig Config(ILogger logger, double delay = 0)
        => BookGetterConfig.GetDefault(new Options
        {
            Timeout = 1, DelayMode = delay == 0 ? 1 : 4, CustomDelaySeconds = delay
        }, logger, siteRequestPolicy: new SiteRequestPolicy());

    private sealed class ImageGetter(BookGetterConfig config, Uri origin, bool relativeRequest = false) : GetterBase(config)
    {
        protected override Uri SystemUrl => origin;
        public Task<TempFile> Image(Uri uri) => SaveImage(uri);
        public override Task<Book> Get(Uri url) => throw new NotSupportedException();
        protected override HttpRequestMessage GetImageRequestMessage(Uri uri)
            => relativeRequest ? new(HttpMethod.Get, new Uri(uri.PathAndQuery, UriKind.Relative)) : base.GetImageRequestMessage(uri);
    }

    private sealed class CaptureLogger : ILogger
    {
        public ConcurrentQueue<string> Warnings { get; } = new();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception error, Func<TState, Exception, string> format)
        {
            if (level >= LogLevel.Warning) Warnings.Enqueue(format(state, error));
        }
    }

    private enum ResponseMode { Normal, StallHeaders, StallBody }
    private sealed record ReceivedRequest(long At, IReadOnlyDictionary<string, string> Headers);

    // Только loopback: настоящий GetDefault/HttpClient/handler pipeline, без сети сайта и без
    // подмены фабрики клиентов. Сервер получает максимум несколько синтетических PNG-байтов.
    private sealed class ImageServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Task> _connections = [];
        private readonly Task _accept;
        private readonly ResponseMode _mode;
        private readonly int _status;
        public Uri Origin { get; }
        public ConcurrentQueue<ReceivedRequest> Requests { get; } = new();

        public ImageServer(ResponseMode mode = ResponseMode.Normal, int status = 200)
        {
            _mode = mode; _status = status;
            _listener.Start();
            Origin = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
            _accept = Accept();
        }

        private async Task Accept()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _connections.Add(Respond(client));
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (SocketException) when (_stop.IsCancellationRequested) { }
        }

        private async Task Respond(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                    if (await reader.ReadLineAsync(_stop.Token) == null) return;
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } line)
                    {
                        var colon = line.IndexOf(':');
                        if (colon > 0) headers[line[..colon]] = line[(colon + 1)..].Trim();
                    }
                    Requests.Enqueue(new ReceivedRequest(Stopwatch.GetTimestamp(), headers));
                    if (_mode == ResponseMode.StallHeaders) await Task.Delay(Timeout.InfiniteTimeSpan, _stop.Token);
                    var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {_status} Test\r\nContent-Type: image/png\r\nContent-Length: {ImageBytes.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(head, _stop.Token);
                    await stream.FlushAsync(_stop.Token);
                    if (_mode == ResponseMode.StallBody) await Task.Delay(Timeout.InfiniteTimeSpan, _stop.Token);
                    await stream.WriteAsync(ImageBytes, _stop.Token);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
                catch (IOException) { } // Клиент вправе закрыть соединение при таймауте/403/429.
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            await _accept;
            await Task.WhenAll(_connections);
            _stop.Dispose();
        }
    }
}
