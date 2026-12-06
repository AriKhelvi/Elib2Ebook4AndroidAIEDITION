using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.RanobesCom;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class RanobesTocTests
{
    private static readonly Uri BookUrl = new("https://ranobes.com/ranobe/161040-the-supreme-magus.html");
    private static readonly Uri TocUrl = new("https://ranobes.com/chapters/161040/");

    [Theory]
    [InlineData("/chapters/161040/")]
    [InlineData("https://ranobes.com/chapters/161040/")]
    [InlineData("//ranobes.com/chapters/161040/")]
    public async Task CardUsesExplicitRootRelativeTocWithoutAddingRanobeDirectory(string href)
    {
        using var fixture = new Fixture(uri => uri.AbsolutePath switch
        {
            "/ranobe/161040-the-supreme-magus.html" => Html(Card(href)),
            "/chapters/161040/" => Html(VuePage(1, 1, 25)),
            "/the-supreme-magus-161040/100001.html" => Html("<div id='arrticle'><p>Текст тестовой главы.</p></div>"),
            _ => throw new InvalidOperationException("Unexpected request: " + uri.AbsolutePath)
        });

        using var book = await fixture.Getter.Get(BookUrl);

        Assert.Equal("Глава 1", Assert.Single(book.Chapters).Title);
        Assert.Equal(new[] { BookUrl.AbsolutePath, TocUrl.AbsolutePath, "/the-supreme-magus-161040/100001.html" }, fixture.Requests.Select(uri => uri.AbsolutePath));
        Assert.DoesNotContain(fixture.Requests, uri => uri.AbsolutePath.StartsWith("/ranobe/chapters/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExplicitLegacySlugTocRemainsSupportedWithoutGuessingFromBookSlug()
    {
        using var fixture = new Fixture(uri => uri.AbsolutePath switch
        {
            "/ranobe/161040-the-supreme-magus.html" => Html(Card("https://ranobes.com/chapters/the-supreme-magus/")),
            "/chapters/the-supreme-magus/" => Html(LegacyPage(1)),
            "/the-supreme-magus-161040/100001.html" => Html("<div id='arrticle'><p>Текст тестовой главы.</p></div>"),
            _ => throw new InvalidOperationException("Unexpected request: " + uri.AbsolutePath)
        });

        using var book = await fixture.Getter.Get(BookUrl);

        Assert.Single(book.Chapters);
        Assert.Equal("/chapters/the-supreme-magus/", fixture.Requests[1].AbsolutePath);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/ranobe/161040-the-supreme-magus.html#chapters")]
    [InlineData("https://outside.invalid/chapters/161040/")]
    [InlineData("https://ranobes.com:444/chapters/161040/")]
    [InlineData("https://user:password@ranobes.com/chapters/161040/")]
    [InlineData("/chapters/999/")]
    [InlineData("/chapters/161040/first")]
    public async Task InvalidTocLinkFailsInsteadOfInventingAnotherAddress(string href)
    {
        using var fixture = new Fixture(_ => Html(Card(href)));

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Getter.Get(BookUrl));

        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task VueReadsAll185PagesAnd4606TextChaptersInChronologicalOrder()
    {
        using var fixture = new Fixture(uri => Html(VuePage(PageNumber(uri), 4606, 25)));
        var selectedCount = 0;
        fixture.Config.ValidateSelectedChapterCount = count => selectedCount = count;

        var chapters = (await fixture.Toc()).ToArray();

        Assert.Equal(185, fixture.Requests.Count);
        Assert.Equal("/chapters/161040/page/185/", fixture.Requests[^1].AbsolutePath);
        Assert.Equal(4606, chapters.Length);
        Assert.Equal(4606, selectedCount);
        Assert.Equal(4606, chapters.Select(chapter => chapter.Url).Distinct().Count());
        Assert.Equal(Enumerable.Range(1, 4606).Select(number => "Глава " + number), chapters.Select(chapter => chapter.Title));
    }

    [Fact]
    public async Task RangeIsAppliedAfterAllPagesAndChronologicalOrdering()
    {
        using var fixture = new Fixture(uri => Html(VuePage(PageNumber(uri), 6, 2)));
        fixture.Config.Options.Start = 2;
        fixture.Config.Options.End = 4;

        var chapters = (await fixture.Toc()).ToArray();

        Assert.Equal(3, fixture.Requests.Count);
        Assert.Equal(new[] { "Глава 2", "Глава 3", "Глава 4" }, chapters.Select(chapter => chapter.Title));
    }

    [Theory]
    [InlineData("book_id", "999")]
    [InlineData("book_link", "\"https://ranobes.com/ranobe/999-other.html\"")]
    [InlineData("book_link", "\"https://outside.invalid/ranobe/161040-the-supreme-magus.html\"")]
    [InlineData("pages_count", "0")]
    [InlineData("pages_count", "2")]
    [InlineData("count_all", "0")]
    [InlineData("count_all", "26")]
    [InlineData("cstart", "2")]
    [InlineData("limit", "0")]
    [InlineData("search", "\"Глава 1\"")]
    [InlineData("chapters", "[]")]
    public async Task VueMetadataMustIdentifyCompleteRequestedUnfilteredPage(string field, string jsonValue)
    {
        using var fixture = new Fixture(_ => Html(VuePage(1, 2, 25, state => state[field] = JsonNode.Parse(jsonValue))));

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Toc());

        Assert.Single(fixture.Requests);
    }

    [Theory]
    [InlineData("id", "\"100999\"")]
    [InlineData("id", "\"../escape\"")]
    [InlineData("title", "\"\"")]
    [InlineData("link", "\"https://outside.invalid/the-supreme-magus-161040/100001.html\"")]
    [InlineData("link", "\"https://ranobes.com/different-book-999/100001.html\"")]
    public async Task VueChapterMetadataMustMatchCurrentBookAndChapter(string field, string jsonValue)
    {
        using var fixture = new Fixture(_ => Html(VuePage(1, 1, 25, state => state["chapters"]![0]![field] = JsonNode.Parse(jsonValue))));

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Toc());

        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task ChangedTotalBetweenPagesDoesNotProducePartialSuccess()
    {
        using var fixture = new Fixture(uri => Html(VuePage(PageNumber(uri), PageNumber(uri) == 1 ? 4 : 3, 2)));

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Toc());

        Assert.Equal(2, fixture.Requests.Count);
    }

    [Fact]
    public async Task RepeatedPageFailsEvenWhenItContainsValidChapters()
    {
        using var fixture = new Fixture(_ => Html(VuePage(1, 4, 2)));

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Toc());

        Assert.Equal(2, fixture.Requests.Count);
    }

    [Fact]
    public async Task DuplicateChapterAcrossDifferentPagesDoesNotSatisfyTotalCount()
    {
        using var fixture = new Fixture(uri => Html(VuePage(PageNumber(uri), 4, 2, state =>
        {
            if (PageNumber(uri) != 2) return;
            state["chapters"]![0]!["id"] = "100004";
            state["chapters"]![0]!["link"] = "https://ranobes.com/the-supreme-magus-161040/100004.html";
        })));

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Toc());

        Assert.Equal(2, fixture.Requests.Count);
    }

    [Fact]
    public async Task IncompleteLastPageDoesNotProduceSuccess()
    {
        using var fixture = new Fixture(uri => Html(VuePage(PageNumber(uri), 4, 2, state =>
        {
            if (PageNumber(uri) == 2) state["chapters"]!.AsArray().RemoveAt(0);
        })));

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Toc());

        Assert.Equal(2, fixture.Requests.Count);
    }

    [Theory]
    [InlineData("<h1>Проверка браузера</h1>")]
    [InlineData("<script>window.__DATA__ = not-json</script>")]
    [InlineData("<script>window.__DATA__ = {}</script>")]
    public async Task MissingOrMalformedNextVuePageNeverBecomesLegacyPartialSuccess(string broken)
    {
        using var fixture = new Fixture(uri => Html(PageNumber(uri) == 1 ? VuePage(1, 4, 2) : broken + LegacyPage(1)));

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Toc());

        Assert.Equal(2, fixture.Requests.Count);
    }

    [Fact]
    public async Task ExcessivePagesAreRejectedInsteadOfSilentlyTruncated()
    {
        using var fixture = new Fixture(_ => Html(VuePage(1, 250001, 25)));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Toc());

        Assert.Contains("Слишком много страниц", error.Message);
        Assert.Single(fixture.Requests);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(429)]
    public async Task HttpFailureIsPreservedWithoutFallbackOrPartialResult(int status)
    {
        using var fixture = new Fixture(uri => PageNumber(uri) == 1 ? Html(VuePage(1, 4, 2)) : new HttpResponseMessage((HttpStatusCode)status));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Toc());

        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Equal(2, fixture.Requests.Count);
    }

    [Fact]
    public async Task LegacyOverlappingPagesAreRejectedInsteadOfDroppingAMissingChapter()
    {
        using var fixture = new Fixture(uri => Html(PageNumber(uri) == 1
            ? LegacyPage(4, 3) + "<div class='pages'><a href='/chapters/161040/page/2/'>2</a></div>"
            : LegacyPage(3, 1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Toc());
        Assert.Equal(2, fixture.Requests.Count);
    }

    [Theory]
    [InlineData("?page=2")]
    [InlineData("https://outside.test/chapters/161040/page/2/")]
    public async Task LegacyUnknownPaginationIsNotSilentlyIgnored(string href)
    {
        using var fixture = new Fixture(_ => Html(LegacyPage(1) + $"<div class='pages'><a href='{href}'>2</a></div>"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Toc());
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task LegacyPagesRemainOrderedAndRangeIsAppliedAfterTraversal()
    {
        using var fixture = new Fixture(uri => Html(PageNumber(uri) == 1
            ? LegacyPage(4, 3) + "<div class='pages'><a href='/chapters/161040/'>1</a><a href='/chapters/161040/page/2/'>2</a></div>"
            : LegacyPage(2, 1)));
        fixture.Config.Options.Start = 2;
        fixture.Config.Options.End = 3;
        var result = await fixture.Toc();
        Assert.Equal(new[] { "Глава 2", "Глава 3" }, result.Select(chapter => chapter.Title));
        Assert.Equal(2, fixture.Requests.Count);
    }

    [Fact]
    public async Task CancellationBeforeTocMakesNoRequest()
    {
        using var fixture = new Fixture(_ => throw new InvalidOperationException());
        fixture.Config.CancellationToken = new CancellationToken(canceled: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Toc());

        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task CancellationAfterFirstPageDoesNotFetchRemainingPages()
    {
        using var cancellation = new CancellationTokenSource();
        using var fixture = new Fixture(_ =>
        {
            cancellation.Cancel();
            return Html(VuePage(1, 4, 2));
        });
        fixture.Config.CancellationToken = cancellation.Token;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Toc());

        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task CancellationIsPassedToPendingTocRequest()
    {
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var config = AfAuditSupport.Config(new PendingHandler(entered), new Options { NoImage = true });
        config.CancellationToken = cancellation.Token;
        using var getter = new RanobesComGetter(config);
        var operation = AfAuditSupport.Invoke<IEnumerable<UrlChapter>>(getter, "GetToc", TocUrl);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private static string Card(string href) => "<h1 class='title'>Верховный Маг</h1><div class='r-fullstory-btns'>" +
        $"<a href='{WebUtility.HtmlEncode(href)}' rel='index' title='Перейти в оглавление'>Оглавление</a></div>";

    private static string LegacyPage(params int[] numbers) => "<div id='dle-content'>" + string.Concat(numbers.Select(number =>
        $"<div class='cat_block cat_line'><a href='/the-supreme-magus-161040/{100000 + number}.html' title='Глава {number}'>Глава</a></div>")) + "</div>";

    private static string VuePage(int page, int total, int limit, Action<JsonObject> mutate = null)
    {
        var upper = total - (page - 1) * limit;
        var count = Math.Min(limit, upper);
        var chapters = Enumerable.Range(upper - count + 1, count).Reverse().Select(number => new
        {
            id = (100000 + number).ToString(), title = "Глава " + number,
            link = $"https://ranobes.com/the-supreme-magus-161040/{100000 + number}.html"
        }).ToArray();
        var state = JsonSerializer.SerializeToNode(new
        {
            book_id = 161040, book_link = BookUrl.AbsoluteUri, book_title = "Верховный Маг", chapters,
            pages_count = (total + limit - 1) / limit, count_all = total, cstart = page, limit, search = ""
        })!.AsObject();
        mutate?.Invoke(state);
        return "<main class='chapters__container'><template v-for='chapter in chapters'><a :href='chapter.link'></a></template></main>" +
               "<script>window.__DATA__ = " + state.ToJsonString() + ";</script>";
    }

    private static int PageNumber(Uri uri) => uri.AbsolutePath.Contains("/page/", StringComparison.Ordinal)
        ? int.Parse(uri.Segments.Last().Trim('/')) : 1;

    private static HttpResponseMessage Html(string html) => new(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

    private sealed class Fixture : IDisposable
    {
        public readonly List<Uri> Requests = [];
        public BookGetterConfig Config { get; }
        public RanobesComGetter Getter { get; }

        public Fixture(Func<Uri, HttpResponseMessage> respond)
        {
            Config = AfAuditSupport.Config(new AfAuditSupport.Handler(request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("ranobes.com", request.RequestUri!.Host);
                Requests.Add(request.RequestUri);
                return respond(request.RequestUri);
            }), new Options { NoImage = true });
            Getter = new RanobesComGetter(Config);
        }

        public Task<IEnumerable<UrlChapter>> Toc() => AfAuditSupport.Invoke<IEnumerable<UrlChapter>>(Getter, "GetToc", TocUrl);
        public void Dispose() => Getter.Dispose();
    }

    private sealed class PendingHandler(TaskCompletionSource entered) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unexpected completion");
        }
    }
}
