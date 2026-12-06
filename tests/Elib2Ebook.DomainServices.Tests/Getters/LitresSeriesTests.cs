using System.Net;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.ExternalServices.Litres;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class LitresSeriesTests
{
    [Theory]
    [InlineData("https://www.litres.ru/book/author/kniga-100/", true, false)]
    [InlineData("https://litres.ru/audiobook/100/", true, false)]
    [InlineData("https://www.litres.ru/100", true, false)]
    [InlineData("http://litres.ru/series/proverka-34/?shared=1", true, true)]
    [InlineData("https://www.litres.ru/serii-knig/?id=34", true, true)]
    [InlineData("https://www.litres.ru/series/0/", false, false)]
    [InlineData("https://www.litres.ru/series/name-34/other", false, false)]
    [InlineData("https://outside.test/series/name-34/", false, false)]
    [InlineData("https://www.litres.ru:444/series/name-34/", false, false)]
    [InlineData("https://user:pass@www.litres.ru/series/name-34/", false, false)]
    [InlineData("ftp://www.litres.ru/100", false, false)]
    public void RecognizesSupportedBookAndSeriesUrlsWithoutRequests(string url, bool accepted, bool series)
    {
        using var fixture = new Fixture(_ => throw new InvalidOperationException());
        Assert.Equal(accepted, fixture.Getter.CanGetSeries(new Uri(url)));
        Assert.Equal(series, fixture.Getter.IsSeriesUrl(new Uri(url)));
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task FindsEveryDeclaredSeriesDeduplicatesAndCanonicalizesLinks()
    {
        using var fixture = new Fixture(_ => Metadata(new
        {
            id = 100, title = "Книга", series = new[]
            {
                Series(34, url: "/series/proverka-34/?tracking=1#part"),
                Series(35, url: "https://outside.test/series/name-35/"),
                Series(34), Series(36, url: "/series/wrong-99/"),
                Series(37, url: "/serii-knig/?id=37&tracking=1")
            }
        }));

        var result = await fixture.Find("https://litres.ru/book/author/kniga-100/");

        Assert.Equal(new[]
        {
            "https://www.litres.ru/series/proverka-34/", "https://www.litres.ru/serii-knig/?id=35",
            "https://www.litres.ru/serii-knig/?id=36", "https://www.litres.ru/serii-knig/?id=37"
        }, result.Select(series => series.Url.AbsoluteUri));
        Assert.Equal(new[] { "/arts/100" }, fixture.Requests);
    }

    [Theory]
    [InlineData("https://litres.ru/series/proverka-34/")]
    [InlineData("https://www.litres.ru/serii-knig/?id=34")]
    public async Task DirectSeriesReadsItsPublicMetadata(string url)
    {
        using var fixture = new Fixture(_ => Metadata(Series()));

        var series = Assert.Single(await fixture.Find(url));

        Assert.Equal("Проверочная серия", series.Title);
        Assert.Equal("https://www.litres.ru/series/proverka-34/", series.Url.AbsoluteUri);
        Assert.Equal(new[] { "/series/34" }, fixture.Requests);
    }

    [Fact]
    public async Task FollowsTerminalPageEvenAfterExpectedCountAndOrdersEveryEditionByMembership()
    {
        using var fixture = new Fixture(path => path switch
        {
            "/series/34" => Metadata(Series(count: 5)),
            "/series/34/arts" => Page([Art(102, 2), Art(104, 1, type: 1), Art(101, 1)], "/api/series/34/arts?offset=3"),
            "/series/34/arts?offset=3" => Page([Art(103, "1.5", type: 4), Art(105, 3, type: 99)], "/foundation/api/series/34/arts?offset=5"),
            "/series/34/arts?offset=5" => Page([]),
            _ => throw new InvalidOperationException("Неожиданный запрос.")
        });

        var result = await fixture.Get();

        Assert.True(result.IsComplete);
        Assert.Equal(5, result.ExpectedCount);
        Assert.Empty(result.Warnings);
        Assert.Equal(new[] { "/audiobook/104/", "/book/101/", "/book/103/", "/book/102/", "/book/105/" }, result.Books.Select(book => book.Url.AbsolutePath));
        Assert.Equal(new[] { "1", "1", "1.5", "2", "3" }, result.Books.Select(book => book.NumberLabel));
        Assert.All(result.Books, book => Assert.Equal("Проверочный автор", book.Author));
        Assert.Null(result.Books[0].UnsupportedReason);
        Assert.Null(result.Books[1].UnsupportedReason);
        Assert.Contains("PDF", result.Books[2].UnsupportedReason);
        Assert.Contains("не поддерживается", result.Books[4].UnsupportedReason);
        Assert.Equal(new[] { "/series/34", "/series/34/arts", "/series/34/arts?offset=3", "/series/34/arts?offset=5" }, fixture.Requests);
    }

    [Fact]
    public async Task MissingNumbersGoLastInTheirOriginalOrderWithoutHidingBooks()
    {
        using var fixture = OnePage([Art(104, null), Art(102, "2"), Art(105, null), Art(101, 1)]);

        var result = await fixture.Get();

        Assert.Equal(new[] { "Книга 101", "Книга 102", "Книга 104", "Книга 105" }, result.Books.Select(book => book.Title));
        Assert.Equal("У 2 книг сайт не указал номер; они показаны в конце.", Assert.Single(result.Warnings));
    }

    [Fact]
    public async Task EntirelyUnnumberedSeriesPreservesSiteOrderAndWarns()
    {
        using var fixture = OnePage([Art(105, null), Art(101, null)]);

        var result = await fixture.Get();

        Assert.Equal(new[] { "Книга 105", "Книга 101" }, result.Books.Select(book => book.Title));
        Assert.Contains("сохранён порядок", Assert.Single(result.Warnings));
    }

    [Fact]
    public async Task LegacySequenceNumberIsUsedWhenArtOrderIsAbsent()
    {
        using var fixture = OnePage([new
        {
            id = 100, art_type = 0, title = "Книга", series = new[] { new { id = 34, sequence_number = "2.5" } }
        }]);

        Assert.Equal("2.5", Assert.Single((await fixture.Get()).Books).NumberLabel);
    }

    [Theory]
    [InlineData("не число")]
    [InlineData("1,5")]
    [InlineData("1/2")]
    public async Task InvalidExplicitNumberIsNotTreatedAsUnnumberedSuccess(string order)
    {
        using var fixture = OnePage([Art(100, order)]);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Get());
    }

    [Fact]
    public async Task EveryBookMustExplicitlyBelongToRequestedSeries()
    {
        using var fixture = OnePage([Art(100, 1, seriesId: 99)]);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Get());
    }

    [Fact]
    public async Task BookLinksNeverPassThroughForeignOriginsOrWrongIds()
    {
        using var fixture = OnePage([
            Art(100, 1, url: "https://outside.test/book/100/"),
            Art(101, 2, url: "/book/wrong-999/"),
            Art(102, 3, type: 1, url: "/book/102/"),
            Art(103, 4, url: "https://litres.ru/book/author/name-103/?tracking=1#part")
        ]);

        var result = await fixture.Get();

        Assert.Equal(new[] { "https://www.litres.ru/book/100/", "https://www.litres.ru/book/101/",
            "https://www.litres.ru/audiobook/102/", "https://www.litres.ru/book/author/name-103/" }, result.Books.Select(book => book.Url.AbsoluteUri));
    }

    [Theory]
    [InlineData("https://outside.test/api/series/34/arts?offset=1")]
    [InlineData("http://api.litres.ru/api/series/34/arts?offset=1")]
    [InlineData("https://user:pass@api.litres.ru/api/series/34/arts?offset=1")]
    [InlineData("/api/series/35/arts?offset=1")]
    [InlineData("/api/arts?series_id=34&offset=1")]
    [InlineData("/api/series/34/arts?offset=1&offset=2")]
    [InlineData("/api/series/34/arts?offset=1&other=1")]
    [InlineData("/api/series/34/arts?offset=invalid")]
    [InlineData("/api/series/34/arts?offset=-1")]
    [InlineData("/api/series/34/arts?offset=0")]
    [InlineData("/api/series/34/arts?offset=1#part")]
    public async Task UnsafeOrRepeatedPaginationFailsBeforeFollowingIt(string next)
    {
        using var fixture = new Fixture(path => path == "/series/34" ? Metadata(Series()) : Page([Art(100, 1)], next));

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Get());

        Assert.Equal(2, fixture.Requests.Count);
    }

    [Fact]
    public async Task RepeatedBookIsNotSilentlyDeduplicatedIntoCompleteSuccess()
    {
        using var fixture = new Fixture(path => path switch
        {
            "/series/34" => Metadata(Series()),
            "/series/34/arts" => Page([Art(100, 1)], "/api/series/34/arts?offset=1"),
            _ => Page([Art(100, 1)])
        });

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Get());
    }

    [Fact]
    public async Task RepeatedPageFailsEvenIfResponseContainsDifferentBooks()
    {
        using var fixture = new Fixture(path => path switch
        {
            "/series/34" => Metadata(Series()),
            "/series/34/arts" => Page([Art(100, 1)], "/api/series/34/arts?offset=1"),
            _ => Page([Art(101, 2)], "https://api.litres.ru/foundation/api/series/34/arts?offset=1")
        });

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Get());

        Assert.Equal(3, fixture.Requests.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task CountMismatchCannotBeReportedAsComplete(int expected)
    {
        using var fixture = new Fixture(path => path == "/series/34" ? Metadata(Series(count: expected)) : Page([Art(100, 1)]));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Get());
    }

    [Fact]
    public async Task EmptyIntermediatePageAndMissingPaginationAreNotSuccess()
    {
        using var empty = new Fixture(path => path == "/series/34" ? Metadata(Series()) : Page([], "/api/series/34/arts?offset=1"));
        await Assert.ThrowsAsync<InvalidDataException>(() => empty.Get());
        using var missing = new Fixture(path => path == "/series/34" ? Metadata(Series()) : Metadata(new[] { Art(100, 1) }));
        await Assert.ThrowsAsync<InvalidDataException>(() => missing.Get());
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(404)]
    public async Task LaterHttpFailureKeepsStatusInsteadOfReturningFirstPage(int status)
    {
        using var fixture = new Fixture(path => path switch
        {
            "/series/34" => Metadata(Series()),
            "/series/34/arts" => Page([Art(100, 1)], "/api/series/34/arts?offset=1"),
            _ => new HttpResponseMessage((HttpStatusCode)status)
        });

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Get());

        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Equal(3, fixture.Requests.Count);
    }

    [Fact]
    public async Task TooManyBooksFailsWithoutTruncationWhetherCountIsKnownOrNot()
    {
        using var known = new Fixture(_ => Metadata(Series(count: BookSeriesLimits.MaximumBooks + 1)));
        await Assert.ThrowsAsync<InvalidDataException>(() => known.Get());
        Assert.Single(known.Requests);
        using var unknown = OnePage(Enumerable.Range(1, BookSeriesLimits.MaximumBooks + 1).Select(id => Art(id, id)).ToArray(), includeCount: false);
        await Assert.ThrowsAsync<InvalidDataException>(() => unknown.Get());
    }

    [Fact]
    public async Task TooManyPagesFailsWithoutReadingPage101()
    {
        var page = 0;
        using var fixture = new Fixture(path => path == "/series/34" ? Metadata(Series())
            : Page([Art(++page, page)], $"/api/series/34/arts?offset={page}"));

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Get());

        Assert.Equal(BookSeriesLimits.MaximumPages + 1, fixture.Requests.Count);
    }

    [Fact]
    public async Task TooManySeriesCannotBeSilentlyTruncated()
    {
        using var fixture = new Fixture(_ => Metadata(new { id = 100, series = Enumerable.Range(1, BookSeriesLimits.MaximumSeries + 1).Select(id => Series(id)).ToArray() }));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Find());
    }

    [Fact]
    public async Task MissingSeriesFieldIsNotTheSameAsConfirmedNoSeries()
    {
        using var missing = new Fixture(_ => Metadata(new { id = 100, title = "Книга" }));
        await Assert.ThrowsAsync<InvalidDataException>(() => missing.Find());
        using var empty = new Fixture(_ => Metadata(new { id = 100, title = "Книга", series = Array.Empty<object>() }));
        Assert.Empty(await empty.Find());
        using var wrong = new Fixture(_ => Metadata(new { id = 101, series = Array.Empty<object>() }));
        await Assert.ThrowsAsync<InvalidDataException>(() => wrong.Find());
    }

    [Fact]
    public async Task WrongSeriesIdentityCannotReturnAnotherCycle()
    {
        using var fixture = new Fixture(_ => Metadata(Series(id: 99)));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Get());
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task CancellationPreventsAnyRequest()
    {
        using var fixture = new Fixture(_ => throw new InvalidOperationException());
        fixture.Config.CancellationToken = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Get());
        Assert.Empty(fixture.Requests);
    }

    private static object Series(int id = 34, int? count = null, string url = "/series/proverka-34/")
        => new { id, name = "Проверочная серия", arts_count = count, url };

    private static object Art(int id, object order, int? type = 0, int seriesId = 34, string url = null) => new
    {
        id, title = "Книга " + id, art_type = type, url,
        persons = new[] { new { role = "author", full_name = "Проверочный автор" } },
        series = new[] { new { id = seriesId, art_order = order } }
    };

    private static HttpResponseMessage Metadata(object data) => AfAuditSupport.Json(new { payload = new { data } });
    private static HttpResponseMessage Page(object[] data, string next = null) => AfAuditSupport.Json(new { payload = new { data, pagination = new { next_page = next } } });
    private static Fixture OnePage(object[] books, bool includeCount = true) => new(path => path == "/series/34"
        ? Metadata(Series(count: includeCount ? books.Length : null)) : Page(books));

    private sealed class Fixture : IDisposable
    {
        public readonly List<string> Requests = [];
        public BookGetterConfig Config { get; }
        public LitresGetter Getter { get; }
        private bool _initialized;
        public Fixture(Func<string, HttpResponseMessage> respond)
        {
            Config = AfAuditSupport.Config(new AfAuditSupport.Handler(request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("https", request.RequestUri.Scheme);
                Assert.Equal("api.litres.ru", request.RequestUri.Host);
                Assert.False(request.Headers.Contains("Authorization"));
                Assert.False(request.Headers.Contains("Session-Id"));
                Assert.False(request.Headers.Contains("Cookie"));
                Assert.Equal("1", Assert.Single(request.Headers.GetValues("app-id")));
                const string prefix = "/foundation/api";
                Assert.StartsWith(prefix, request.RequestUri.AbsolutePath);
                var path = request.RequestUri.PathAndQuery[prefix.Length..];
                // Только публичные карточки и каталог серии: ни входа, ни обложек, ни файлов/глав.
                Assert.Matches("^/(arts/[0-9]+|series/[0-9]+(/arts(\\?offset=[0-9]+)?)?)$", path);
                Requests.Add(path);
                return respond(path);
            }));
            Getter = new LitresGetter(Config);
        }
        private async Task Init()
        {
            if (_initialized) return;
            await Getter.Init();
            _initialized = true;
        }
        public async Task<IReadOnlyList<BookSeriesLink>> Find(string url = "https://www.litres.ru/100")
        {
            await Init();
            return await Getter.FindSeriesAsync(new Uri(url));
        }
        public async Task<BookSeries> Get()
        {
            await Init();
            return await Getter.GetSeriesAsync(new Uri("https://www.litres.ru/series/proverka-34/"));
        }
        public void Dispose() { Getter.Dispose(); Config.Dispose(); }
    }
}
