using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.Litnet.Getters;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public class LitnetReaderFallbackTests
{
    private const long BookId = 581923;
    private static readonly Uri BookUrl = new($"https://litnet.com/book/{BookId}");
    private const string FirstToken = "private-browser-token";
    private const string SecondToken = "private-refreshed-token";
    // Неполный архив не обязательно содержит первые главы: проверяем непоследовательные ID.
    private static readonly long[] ArchivedIds = [2, 4, 7, 12, 17, 19, 24];

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task AuthorizedIncompleteArchiveReadsOnlyMissingChaptersAndKeepsTocOrder(bool? access)
    {
        var backend = new Backend { Access = _ => access };
        var calls = new List<string>();
        using var config = AfAuditSupport.Config(backend, BrowserOptions(calls));
        using var getter = new LitnetGetter(config);
        await getter.Authorize();

        using var book = await getter.GetPreview(BookUrl);

        Assert.Equal(Enumerable.Range(1, 25).Select(id => (long)id), Assert.Single(backend.Batches));
        Assert.Equal(Enumerable.Range(1, 25).Select(id => (long)id).Except(ArchivedIds), backend.ReaderRequests.Select(x => x.Id));
        Assert.Equal(18, backend.ReaderRequests.Count);
        Assert.Equal(Enumerable.Range(1, 25).Select(id => $"Глава {id}"), book.Chapters.Select(chapter => chapter.Title));
        Assert.Equal(Enumerable.Range(1, 25).Select(id => $"<p>Текст {id}</p>"), book.Chapters.Select(chapter => chapter.Content));
        Assert.Equal([null], calls);
        Assert.Equal(1, backend.MetadataRequests);
        Assert.Equal(1, backend.TocRequests);
        Assert.Null(config.Client.DefaultRequestHeaders.Authorization);
        Assert.False(config.Client.DefaultRequestHeaders.Contains("Cookie"));
    }

    [Fact]
    public async Task AnonymousIncompleteArchiveDoesNotUseReaderOrReturnPartialBook()
    {
        var backend = new Backend();
        using var config = AfAuditSupport.Config(backend, new Options { NoImage = true });
        using var getter = new LitnetGetter(config);
        await getter.Authorize();

        var error = await Assert.ThrowsAsync<LitnetIncompleteChapterArchiveException>(() => getter.GetPreview(BookUrl));

        Assert.Equal(25, error.RequestedCount);
        Assert.Equal(7, error.ReceivedCount);
        Assert.Single(backend.Batches);
        Assert.Empty(backend.ReaderRequests);
    }

    [Fact]
    public async Task CompleteArchiveDoesNotUseReader()
    {
        var backend = new Backend { ArchiveResponse = ids => LitnetArchiveTestSupport.Response(ids
            .Select(id => (id, JsonSerializer.Serialize(new[] { $"<p>Текст {id}</p>" })))) };
        using var config = AfAuditSupport.Config(backend, BrowserOptions([]));
        using var getter = new LitnetGetter(config);
        await getter.Authorize();

        using var book = await getter.GetPreview(BookUrl);

        Assert.Equal(25, book.Chapters.Count());
        Assert.Single(backend.Batches);
        Assert.Empty(backend.ReaderRequests);
    }

    [Fact]
    public async Task ReaderHonorsSelectedRangeAndNeverRequestsExplicitlyClosedChapters()
    {
        var backend = new Backend { Access = id => id != 8 && id != 10 };
        var options = BrowserOptions([]);
        options.Start = 6;
        options.End = 12;
        using var config = AfAuditSupport.Config(backend, options);
        using var getter = new LitnetGetter(config);
        await getter.Authorize();

        using var book = await getter.GetPreview(BookUrl);

        Assert.Equal(new long[] { 6, 7, 9, 11, 12 }, Assert.Single(backend.Batches));
        Assert.Equal(new long[] { 6, 9, 11 }, backend.ReaderRequests.Select(x => x.Id));
        Assert.Equal(new[] { "Глава 6", "Глава 7", "Глава 9", "Глава 11", "Глава 12" }, book.Chapters.Select(x => x.Title));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task ReaderDeniedOrLimitedStopsImmediatelyWithoutRefreshOrAnotherChapter(HttpStatusCode status)
    {
        var backend = new Backend
        {
            ReaderResponse = (id, _) => id == 3
                ? new(status) { Content = new StringContent("{\"error_code\":105}") }
                : Reader(id)
        };
        var calls = new List<string>();
        using var config = AfAuditSupport.Config(backend, BrowserOptions(calls));
        using var getter = new LitnetGetter(config);
        await getter.Authorize();

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => getter.GetPreview(BookUrl));

        Assert.Equal(status, error.StatusCode);
        Assert.Equal(new long[] { 1, 3 }, backend.ReaderRequests.Select(x => x.Id));
        Assert.Equal([null], calls);
        Assert.Single(backend.Batches);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task ArchiveDeniedOrLimitedDoesNotSwitchToReader(HttpStatusCode status)
    {
        var backend = new Backend { ArchiveResponse = _ => new(status) { Content = new StringContent("{}") } };
        var calls = new List<string>();
        using var config = AfAuditSupport.Config(backend, BrowserOptions(calls));
        using var getter = new LitnetGetter(config);
        await getter.Authorize();

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => getter.GetPreview(BookUrl));

        Assert.Equal(status, error.StatusCode);
        Assert.Equal([null], calls);
        Assert.Single(backend.Batches);
        Assert.Empty(backend.ReaderRequests);
    }

    [Theory]
    [InlineData("invalid-zip")]
    [InlineData("invalid-present-text")]
    [InlineData("duplicate-id")]
    [InlineData("unexpected-id")]
    public async Task InvalidArchiveIsNotTreatedAsRecoverableMissingChapters(string kind)
    {
        var encrypted = LitnetArchiveTestSupport.Encrypt("[\"<p>Текст 2</p>\"]");
        var bytes = kind switch
        {
            "invalid-zip" => Encoding.UTF8.GetBytes("not a zip"),
            "invalid-present-text" => LitnetArchiveTestSupport.Archive([("2.gz", new byte[] { 1, 2, 3 })]),
            "duplicate-id" => LitnetArchiveTestSupport.Archive([("2.gz", encrypted), ("2.gz", encrypted)]),
            _ => LitnetArchiveTestSupport.Archive([("999.gz", encrypted)])
        };
        var backend = new Backend { ArchiveResponse = _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) } };
        using var config = AfAuditSupport.Config(backend, BrowserOptions([]));
        using var getter = new LitnetGetter(config);
        await getter.Authorize();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.GetPreview(BookUrl));

        Assert.Contains("Неполная книга не будет сохранена", error.Message);
        Assert.Single(backend.Batches);
        Assert.Empty(backend.ReaderRequests);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"chapterId\":99,\"bookId\":581923,\"content\":\"<p>wrong chapter</p>\"}")]
    [InlineData("{\"chapterId\":99,\"bookId\":581923,\"content\":\"private-browser-token\"}")]
    [InlineData("{\"chapterId\":1,\"bookId\":42,\"content\":\"<p>wrong book</p>\"}")]
    [InlineData("{\"chapterId\":1,\"content\":\"<p>missing book</p>\"}")]
    [InlineData("{\"chapterId\":\"1\",\"bookId\":581923,\"content\":\"<p>wrong id type</p>\"}")]
    [InlineData("{\"chapterId\":1,\"bookId\":581923,\"content\":null}")]
    [InlineData("{\"chapterId\":1,\"bookId\":581923,\"content\":\"\"}")]
    [InlineData("{\"chapterId\":1,\"bookId\":581923,\"content\":\" <p>&nbsp;</p> \"}")]
    [InlineData("{\"chapterId\":1,\"bookId\":581923,\"content\":{\"text\":\"invalid shape\"}}")]
    public async Task InvalidReaderResponseCannotProducePartialOrWrongBook(string json)
    {
        var backend = new Backend { ReaderResponse = (_, _) => new(HttpStatusCode.OK) { Content = new StringContent(json) } };
        using var config = AfAuditSupport.Config(backend, BrowserOptions([]));
        using var getter = new LitnetGetter(config);
        await getter.Authorize();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.GetPreview(BookUrl));

        Assert.Contains("Неполная книга не будет сохранена", error.Message);
        Assert.DoesNotContain(FirstToken, error.ToString());
        Assert.Equal(new long[] { 1 }, backend.ReaderRequests.Select(x => x.Id));
        Assert.Single(backend.Batches);
    }

    [Fact]
    public async Task OversizedReaderResponseIsRejectedBeforeReturningBook()
    {
        var backend = new Backend { ReaderResponse = (id, _) =>
        {
            var response = Reader(id);
            response.Content.Headers.ContentLength = 256L * 1024 * 1024;
            return response;
        } };
        using var config = AfAuditSupport.Config(backend, BrowserOptions([]));
        using var getter = new LitnetGetter(config);
        await getter.Authorize();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.GetPreview(BookUrl));

        Assert.Contains("Неполная книга не будет сохранена", error.Message);
        Assert.Single(backend.ReaderRequests);
        Assert.Single(backend.Batches);
    }

    [Fact]
    public async Task Reader401RefreshesOnlyRejectedRequestAndReusesNewToken()
    {
        var backend = new Backend { ReaderResponse = (id, attempt) => id == 1 && attempt == 1
            ? new(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") } : Reader(id) };
        var calls = new List<string>();
        using var config = AfAuditSupport.Config(backend, BrowserOptions(calls));
        using var getter = new LitnetGetter(config);
        await getter.Authorize();

        using var book = await getter.GetPreview(BookUrl);

        Assert.Equal(25, book.Chapters.Count());
        Assert.Equal([null, FirstToken], calls);
        Assert.Equal(19, backend.ReaderRequests.Count);
        Assert.Equal(FirstToken, backend.ReaderRequests[0].Token);
        Assert.Equal(1, backend.ReaderRequests[0].Id);
        Assert.Equal(1, backend.ReaderRequests[1].Id);
        Assert.All(backend.ReaderRequests.Skip(1), request => Assert.Equal(SecondToken, request.Token));
        Assert.Single(backend.Batches);
        Assert.Null(config.Client.DefaultRequestHeaders.Authorization);
    }

    [Fact]
    public async Task Reader401TwiceDoesNotRefreshForeverOrRequestFollowingChapter()
    {
        var backend = new Backend { ReaderResponse = (_, _) => new(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") } };
        var calls = new List<string>();
        using var config = AfAuditSupport.Config(backend, BrowserOptions(calls));
        using var getter = new LitnetGetter(config);
        await getter.Authorize();

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => getter.GetPreview(BookUrl));

        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
        Assert.Equal([null, FirstToken], calls);
        Assert.Equal(new long[] { 1, 1 }, backend.ReaderRequests.Select(x => x.Id));
        Assert.Single(backend.Batches);
    }

    [Fact]
    public async Task CancellationReachesActiveReaderAndStopsWithoutPartialSuccess()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        var backend = new Backend { ReaderAsync = async (_, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Отменённый запрос не должен завершиться успешно.");
        } };
        using var config = AfAuditSupport.Config(backend, BrowserOptions([]));
        config.CancellationToken = cancel.Token;
        using var getter = new LitnetGetter(config);
        await getter.Authorize();
        var download = getter.GetPreview(BookUrl);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Single(backend.ReaderRequests);
        Assert.Single(backend.Batches);
    }

    private static Options BrowserOptions(List<string> calls) => new()
    {
        NoImage = true,
        LitnetSessionProvider = (rejected, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            calls.Add(rejected);
            return Task.FromResult(new BrowserAuthSession(rejected == null ? FirstToken : SecondToken, "browser-device"));
        }
    };

    private static HttpResponseMessage Reader(long id) => AfAuditSupport.Json(new
    {
        chapterId = id, bookId = BookId, content = $"<p>Текст {id}</p>", nextChapterId = id == 25 ? (long?)null : id + 1
    });

    private sealed record ReaderRequest(long Id, string Token);

    private sealed class Backend : HttpMessageHandler
    {
        public Func<long, bool?> Access { get; init; } = _ => true;
        public Func<long[], HttpResponseMessage> ArchiveResponse { get; init; }
        public Func<long, int, HttpResponseMessage> ReaderResponse { get; init; }
        public Func<long, CancellationToken, Task<HttpResponseMessage>> ReaderAsync { get; init; }
        public List<long[]> Batches { get; } = [];
        public List<ReaderRequest> ReaderRequests { get; } = [];
        public int MetadataRequests { get; private set; }
        public int TocRequests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https", uri.Scheme);
            Assert.Equal(443, uri.Port);
            HttpResponseMessage response;
            if (uri.Host == "superapi.litnet.com")
            {
                Assert.Empty(uri.Query);
                Assert.False(request.Headers.Contains("Cookie"));
                Assert.True(request.Headers.Host == null || request.Headers.Host == "superapi.litnet.com");
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                var token = request.Headers.Authorization?.Parameter;
                Assert.Contains(token, new[] { FirstToken, SecondToken });
                var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal(4, segments.Length);
                Assert.Equal("v2", segments[0]);
                Assert.Equal("chapters", segments[1]);
                Assert.Equal("content", segments[3]);
                var id = long.Parse(segments[2]);
                ReaderRequests.Add(new(id, token));
                var attempt = ReaderRequests.Count(x => x.Id == id);
                response = ReaderAsync != null ? await ReaderAsync(id, ct) : ReaderResponse?.Invoke(id, attempt) ?? Reader(id);
            }
            else
            {
                Assert.Equal("sapi.litnet.com", uri.Host);
                Assert.Null(request.Headers.Authorization);
                var query = HttpUtility.ParseQueryString(uri.Query);
                switch (uri.AbsolutePath)
                {
                    case "/v1/registration/registration-by-device":
                        response = AfAuditSupport.Json(new { token = "guest-token" });
                        break;
                    case "/v1/book/get/581923":
                        MetadataRequests++;
                        response = AfAuditSupport.Json(new { title = "Книга", url = BookUrl.AbsoluteUri, author_name = "Автор", lang = "ru" });
                        break;
                    case "/v1/book/contents":
                        TocRequests++;
                        response = AfAuditSupport.Json(Enumerable.Range(1, 25).Select(id => new { id, title = $"Глава {id}", access = Access(id) }));
                        break;
                    case "/v1/book/text/get-chapters":
                        var ids = (query.GetValues("chapter_ids[]") ?? []).Select(long.Parse).ToArray();
                        Batches.Add(ids);
                        response = ArchiveResponse?.Invoke(ids) ?? LitnetArchiveTestSupport.Response(ids.Where(ArchivedIds.Contains)
                            .Reverse().Select(id => (id, JsonSerializer.Serialize(new[] { $"<p>Текст {id}</p>" }))));
                        break;
                    default:
                        throw new InvalidOperationException("Неожиданный маршрут: повтор входа или иной способ загрузки.");
                }
            }
            response.RequestMessage = request;
            return response;
        }
    }
}
