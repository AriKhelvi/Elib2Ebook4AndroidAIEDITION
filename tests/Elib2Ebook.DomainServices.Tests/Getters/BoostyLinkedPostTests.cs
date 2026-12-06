using System.Net;
using System.Text.Json;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.Boosty;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class BoostyLinkedPostTests
{
    private static readonly Guid A = new("00000000-0000-0000-0000-000000000001");
    private static readonly Guid B = new("00000000-0000-0000-0000-000000000002");
    private static readonly Guid C = new("00000000-0000-0000-0000-000000000003");
    private static readonly Guid D = new("00000000-0000-0000-0000-000000000004");
    private static readonly Guid E = new("00000000-0000-0000-0000-000000000005");
    private static Uri Url(Guid id) => new($"https://boosty.to/test/posts/{id}");

    [Fact]
    public async Task OptInFollowsOnlySameAuthorContentLinksInDepthFirstOrderWithoutDuplicates()
    {
        var requests = new List<Guid>();
        using var getter = Getter(Graph(), requests, new Options { BoostyFollowPostLinks = true, NoImage = true });
        using var book = await getter.Get(Url(A));

        Assert.Equal(new[] { A, B, D, C }, requests);
        Assert.Equal(new[] { "A", "B", "D", "C" }, book.Chapters.Select(chapter => chapter.Title));
        Assert.Equal("A", book.Title);
        Assert.Contains("Перейти к главе", book.Chapters.First().Content);
        Assert.All(book.Chapters, chapter => Assert.Empty(chapter.Images));
    }

    [Theory]
    [InlineData("https://www.boosty.to")]
    [InlineData("https://WWW.BOOSTY.TO")]
    [InlineData("//www.boosty.to")]
    public async Task WwwLinksUseCanonicalHostAndDoNotDuplicatePosts(string origin)
    {
        var graph = new Dictionary<Guid, string>
        {
            [A] = Page(A, "A", $"<a href='{origin}/test/posts/{B}?from=feed#chapter'>Глава</a>{Link(B)}"),
            [B] = Page(B, "B", "Текст главы")
        };
        var requests = new List<Guid>();
        using var getter = Getter(graph, requests, new Options { BoostyFollowPostLinks = true, NoImage = true });
        using var book = await getter.Get(Url(A));

        Assert.Equal(new[] { A, B }, requests);
        Assert.Equal(new[] { "A", "B" }, book.Chapters.Select(chapter => chapter.Title));
    }

    [Fact]
    public async Task DisabledOptionPreservesSinglePostEvenWithValidChapterLinks()
    {
        var requests = new List<Guid>();
        using var getter = Getter(Graph(), requests, new Options { NoImage = true });
        using var book = await getter.Get(Url(A));

        Assert.Equal(new[] { A }, requests);
        Assert.Equal("A", Assert.Single(book.Chapters).Title);
    }

    [Theory]
    [InlineData("positions")]
    [InlineData("names")]
    [InlineData("tail")]
    public async Task RangeSelectsCollectedPostsWithoutRepeatingTheirRequests(string mode)
    {
        var options = new Options { BoostyFollowPostLinks = true, NoImage = true };
        if (mode == "positions") { options.Start = 2; options.End = 3; }
        if (mode == "names") { options.StartName = "B"; options.EndName = "D"; }
        if (mode == "tail") options.Start = -2;
        var requests = new List<Guid>();
        using var getter = Getter(Graph(), requests, options);
        using var book = await getter.Get(Url(A));

        Assert.Equal(new[] { A, B, D, C }, requests);
        Assert.Equal(mode == "tail" ? new[] { "D", "C" } : new[] { "B", "D" }, book.Chapters.Select(chapter => chapter.Title));
        Assert.Equal(mode == "tail" ? 3 : 2, options.SelectedChapterRange.First);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreviewOrNoChaptersDoesNotTraverseAndDownloadReusesSeed(bool noChapters)
    {
        var options = new Options { BoostyFollowPostLinks = true, NoImage = true, NoChapters = noChapters };
        var requests = new List<Guid>();
        using var getter = Getter(Graph(), requests, options);
        using var preview = noChapters ? await getter.Get(Url(A)) : await getter.GetPreview(Url(A));
        Assert.Empty(preview.Chapters);
        Assert.Equal(new[] { A }, requests);
        options.NoChapters = false;
        using var book = await getter.Get(Url(A));
        Assert.Equal(new[] { A, B, D, C }, requests);
        Assert.Equal(4, book.Chapters.Count());
    }

    [Theory]
    [InlineData("locked", "не предоставил доступ")]
    [InlineData("empty", "пустое содержимое")]
    [InlineData("missing", "разметка")]
    [InlineData("other-post", "другую публикацию")]
    public async Task BrokenLinkedPostCannotTurnIntoSuccessfulPartialBook(string scenario, string reason)
    {
        var graph = Graph();
        graph[B] = scenario switch
        {
            "locked" => Page(B, "B", "Рекламный отрывок", access: false),
            "empty" => Page(B, "B", " "),
            "missing" => Page(B, "B", "Текст").Replace("article", "section"),
            _ => Page(D, "D", "Пост другого адреса")
        };
        var requests = new List<Guid>();
        using var getter = Getter(graph, requests, new Options { BoostyFollowPostLinks = true });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(Url(A)));

        Assert.Contains("Неполная книга не будет сохранена", error.Message);
        Assert.Contains(reason, error.Message);
        Assert.Contains(Url(B).ToString(), error.Message);
        Assert.Equal(new[] { A, B }, requests);
    }

    [Fact]
    public async Task LinkedPostHttpFailurePreservesCauseAndStopsBeforeRemainingLinks()
    {
        var requests = new List<Guid>();
        using var config = AfAuditSupport.Config(new AfAuditSupport.Handler(request =>
        {
            var id = Guid.Parse(request.RequestUri!.Segments[^1]);
            requests.Add(id);
            return new(id == A ? HttpStatusCode.OK : HttpStatusCode.Forbidden)
            { Content = new StringContent(id == A ? Graph()[A] : "denied") };
        }), new Options { BoostyFollowPostLinks = true });
        using var getter = new BoostyGetter(config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(Url(A)));
        Assert.IsType<HttpRequestException>(error.InnerException);
        Assert.Equal(new[] { A, B }, requests);
    }

    [Fact]
    public async Task CancellationDuringLinkedPostDoesNotStartLaterPosts()
    {
        using var stop = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new PendingLinkedHandler(started);
        using var config = AfAuditSupport.Config(handler, new Options { BoostyFollowPostLinks = true });
        config.CancellationToken = stop.Token;
        using var getter = new BoostyGetter(config);
        var pending = getter.Get(Url(A));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(new[] { A, B }, handler.Requests);
    }

    [Fact]
    public async Task GraphLimitFailsInsteadOfSilentlyTruncatingOrRecursingOnTheCallStack()
    {
        var requests = 0;
        var ids = Enumerable.Range(1, BoostyGetter.MaxLinkedPosts + 1)
            .Select(number => new Guid(number, 0, 0, new byte[8])).ToArray();
        var index = ids.Select((id, i) => (id, i)).ToDictionary(pair => pair.id, pair => pair.i);
        using var config = AfAuditSupport.Config(new AfAuditSupport.Handler(request =>
        {
            requests++;
            var id = Guid.Parse(request.RequestUri!.Segments[^1]);
            var position = index[id];
            return Html(Page(id, "Глава " + position, Link(ids[position + 1])));
        }), new Options { BoostyFollowPostLinks = true });
        using var getter = new BoostyGetter(config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(Url(ids[0])));
        Assert.Contains(BoostyGetter.MaxLinkedPosts.ToString(), error.Message);
        Assert.Contains("Неполная книга", error.Message);
        Assert.Equal(BoostyGetter.MaxLinkedPosts, requests);
    }

    [Fact]
    public async Task BlogAddressWithOptInRequestsExplicitPostInsteadOfCrawlingWholeBlog()
    {
        using var config = AfAuditSupport.Config(new AfAuditSupport.Handler(_ => throw new Exception("Сеть не ожидалась")),
            new Options { BoostyFollowPostLinks = true });
        using var getter = new BoostyGetter(config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri("https://boosty.to/test")));
        Assert.Contains("отдельный пост", error.Message);
    }

    [Theory]
    [InlineData("26|25|24", "24|25|26")]
    [InlineData("1|10|2", "1|2|10")]
    [InlineData("24|25|26", "24|25|26")]
    [InlineData("26|25.5|25|25,25", "25|25,25|25.5|26")]
    public async Task ChapterNumbersOrderLinkedPostsNaturallyAndKeepUnnumberedContentsFirst(string input, string expected)
    {
        static string Title(string number) => $"Ping-Понг! - демо Глава {number} ( 10 стр )";
        var titles = new[] { "Ping-Понг" }.Concat(input.Split('|').Select(Title)).ToArray();
        var requests = new List<Guid>();
        using var getter = Getter(SequenceGraph(titles), requests, new Options { BoostyFollowPostLinks = true, NoImage = true });
        using var book = await getter.Get(Url(A));

        Assert.Equal(new[] { "Ping-Понг" }.Concat(expected.Split('|').Select(Title)), book.Chapters.Select(chapter => chapter.Title));
        Assert.Equal("Ping-Понг", book.Title);
        Assert.Equal(titles.Length, requests.Distinct().Count());
        Assert.Equal(titles.Length, requests.Count); // Сортировка не повторяет запросы.
    }

    [Fact]
    public async Task NumberedSeedParticipatesInOrderingInsteadOfPinningLatestChapterFirst()
    {
        var requests = new List<Guid>();
        using var getter = Getter(SequenceGraph("Глава 26", "Глава 25", "Глава 24"), requests,
            new Options { BoostyFollowPostLinks = true, NoImage = true });
        using var book = await getter.Get(Url(A));

        Assert.Equal(new[] { "Глава 24", "Глава 25", "Глава 26" }, book.Chapters.Select(chapter => chapter.Title));
        Assert.Equal("Глава 26", book.Title); // Метаданные исходной ссылки не подменяем названием другой главы.
    }

    [Fact]
    public async Task VolumeChapterAndPartNumbersDefineReadingOrder()
    {
        var titles = new[]
        {
            "Оглавление", "Том 2. Глава 1", "Том 1. Глава 25. Часть 2",
            "Volume 1. Chapter 25. Part 1", "Том 1. Глава 24"
        };
        var requests = new List<Guid>();
        using var getter = Getter(SequenceGraph(titles), requests, new Options { BoostyFollowPostLinks = true, NoImage = true });
        using var book = await getter.Get(Url(A));

        Assert.Equal(new[] { titles[0], titles[4], titles[3], titles[2], titles[1] }, book.Chapters.Select(chapter => chapter.Title));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartBeforeChapterIsAnOuterPartRatherThanAChapterFragment(bool reverse)
    {
        var titles = new[] { "Часть 1. Глава 2", "Часть 2. Глава 1" };
        var input = new[] { "Оглавление" }.Concat(reverse ? titles.Reverse() : titles).ToArray();
        var requests = new List<Guid>();
        using var getter = Getter(SequenceGraph(input), requests, new Options { BoostyFollowPostLinks = true, NoImage = true });
        using var book = await getter.Get(Url(A));

        Assert.Equal(new[] { "Оглавление" }.Concat(titles), book.Chapters.Select(chapter => chapter.Title));
    }

    [Fact]
    public async Task OuterPartsAndChapterFragmentsAreSeparateOrderingLevels()
    {
        var titles = new[]
        {
            "Часть 2. Глава 1. Часть 1", "Часть 1. Глава 2. Часть 2", "Часть 1. Глава 2. Часть 1"
        };
        var requests = new List<Guid>();
        using var getter = Getter(SequenceGraph(titles), requests, new Options { BoostyFollowPostLinks = true, NoImage = true });
        using var book = await getter.Get(Url(A));

        Assert.Equal(new[] { titles[2], titles[1], titles[0] }, book.Chapters.Select(chapter => chapter.Title));
    }

    [Theory]
    [InlineData("Том 1. Глава 24", "Глава 25")]
    [InlineData("Часть 1. Глава 24", "Глава 25")]
    [InlineData("Том 1. Часть 1. Глава 24", "Том 1. Глава 25")]
    public async Task IncompleteVolumeOrOuterPartInformationFallsBackToChapterNumbers(string earlier, string later)
    {
        var requests = new List<Guid>();
        using var getter = Getter(SequenceGraph("Оглавление", later, earlier), requests,
            new Options { BoostyFollowPostLinks = true, NoImage = true });
        using var book = await getter.Get(Url(A));

        Assert.Equal(new[] { "Оглавление", earlier, later }, book.Chapters.Select(chapter => chapter.Title));
    }

    [Fact]
    public async Task EqualNumbersKeepSourceOrderAndPageCountsDoNotBecomeChapterNumbers()
    {
        var titles = new[]
        {
            "Предисловие (26 стр)", "Chapter 2: original", "Глава 2: дополнение",
            "Вставка от 05.12.2026 (1 стр)", "Глава 1: начало"
        };
        var requests = new List<Guid>();
        using var getter = Getter(SequenceGraph(titles), requests, new Options { BoostyFollowPostLinks = true, NoImage = true });
        using var book = await getter.Get(Url(A));

        Assert.Equal(new[] { titles[0], titles[4], titles[1], titles[3], titles[2] }, book.Chapters.Select(chapter => chapter.Title));
    }

    [Theory]
    [InlineData("positions")]
    [InlineData("names")]
    [InlineData("tail")]
    public async Task RangeIsAppliedAfterNumberedChaptersAreSorted(string mode)
    {
        var options = new Options { BoostyFollowPostLinks = true, NoImage = true };
        if (mode == "positions") { options.Start = 2; options.End = 3; }
        if (mode == "names") { options.StartName = "Глава 24"; options.EndName = "Глава 25"; }
        if (mode == "tail") options.Start = -2;
        var requests = new List<Guid>();
        using var getter = Getter(SequenceGraph("Оглавление", "Глава 26", "Глава 25", "Глава 24"), requests, options);
        using var book = await getter.Get(Url(A));

        Assert.Equal(mode == "tail" ? new[] { "Глава 25", "Глава 26" } : new[] { "Глава 24", "Глава 25" },
            book.Chapters.Select(chapter => chapter.Title));
        Assert.Equal(mode == "tail" ? 3 : 2, options.SelectedChapterRange.First);
        Assert.Equal(mode == "tail" ? "Глава 25" : "Глава 24", options.SelectedChapterRange.FirstTitle);
        Assert.Equal(4, requests.Count);
    }

    private static Dictionary<Guid, string> SequenceGraph(params string[] titles)
    {
        var ids = Enumerable.Range(1, titles.Length).Select(number => Guid.Parse($"00000000-0000-0000-0000-{number:D12}")).ToArray();
        return ids.Select((id, index) => new
        {
            Id = id,
            Html = Page(id, titles[index], $"<p>Текст {index}</p>" + (index + 1 < ids.Length ? Link(ids[index + 1]) : ""))
        }).ToDictionary(item => item.Id, item => item.Html);
    }

    private static Dictionary<Guid, string> Graph() => new()
    {
        [A] = Page(A, "A", $"<p>Обновление</p>{Link(B)}{Link(C)}" +
            $"<a href='{Url(B)}?from=feed#chapter'>Повтор</a>" +
            $"<a href='https://boosty.to/other/posts/{E}'>Другой автор</a>" +
            $"<a href='http://boosty.to/test/posts/{E}'>HTTP</a>" +
            $"<a href='https://boosty.to.evil.test/test/posts/{E}'>Другой хост</a>" +
            $"<a href='https://user@boosty.to/test/posts/{E}'>Userinfo</a>" +
            $"<a href='https://boosty.to:8443/test/posts/{E}'>Другой порт</a>" +
            "<a href='/test'>Профиль</a><a href='/file.zip'>Вложение</a>", recommendation: E),
        [B] = Page(B, "B", $"<p>Глава B</p>{Link(A)}<a href='/test/posts/{D}'><img src='/link-only.png'/></a>"),
        [C] = Page(C, "C", $"<p>Глава C</p>{Link(D)}"),
        [D] = Page(D, "D", $"<p>Глава D</p>{Link(B)}")
    };

    private static BoostyGetter Getter(Dictionary<Guid, string> graph, List<Guid> requests, Options options)
        => new(AfAuditSupport.Config(new AfAuditSupport.Handler(request =>
        {
            Assert.Equal("boosty.to", request.RequestUri!.Host);
            Assert.StartsWith("/test/posts/", request.RequestUri.AbsolutePath);
            Assert.Empty(request.RequestUri.Query);
            Assert.Empty(request.RequestUri.Fragment);
            var id = Guid.Parse(request.RequestUri.Segments[^1]);
            requests.Add(id);
            return Html(graph[id]);
        }), options));

    private static string Link(Guid id) => $"<a href='{Url(id)}'>Перейти к главе</a>";
    private static HttpResponseMessage Html(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    private static string Page(Guid id, string title, string body, bool access = true, Guid? recommendation = null)
        => "<html><h1>Автор</h1><script id='initial-state' type='text/plain'>" +
           JsonSerializer.Serialize(new { posts = new { postsList = new { data = new { posts = new[] { new { id, hasAccess = access } } } } } }) +
           $"</script><div data-post-id='{id}'><div data-test-id='COMMON_POST_POSTCONTENT:ROOT'><article>" +
           $"<h1 data-test-id='COMMON_POST_POSTCONTENT:TITLE'>{title}</h1>{body}</article></div></div>" +
           (recommendation.HasValue ? $"<aside>{Link(recommendation.Value)}</aside>" : "") + "</html>";

    private sealed class PendingLinkedHandler(TaskCompletionSource started) : HttpMessageHandler
    {
        public List<Guid> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var id = Guid.Parse(request.RequestUri!.Segments[^1]);
            Requests.Add(id);
            if (id == A) return Html(Graph()[A]);
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new Exception("Ожидалась отмена");
        }
    }
}
