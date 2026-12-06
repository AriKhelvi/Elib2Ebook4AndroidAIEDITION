using System.Net;
using System.Text.Json;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.ExternalServices.BookRiver;
using Elib2Ebook.ExternalServices.Litgorod;
using Elib2Ebook.ExternalServices.LitLife;
using Elib2Ebook.ExternalServices.Readli;
using Elib2Ebook.ExternalServices.TopLiba.Getters;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class HtmlBookSeriesTests
{
    [Theory]
    [InlineData("bookriver.ru", "/book/test", "/series/author/cycle")]
    [InlineData("litgorod.ru", "/books/view/12", "/@3/cycle/45")]
    [InlineData("topliba.com", "/books/12", "/series/45")]
    [InlineData("litlife.club", "/books/12", "/sequences/45")]
    [InlineData("readli.net", "/test-book/", "/serie/45/page/2/")]
    public void RoutingAcceptsOnlyKnownAddressesWithoutNetwork(string host, string book, string series)
    {
        using var fixture = new Fixture(host, _ => throw new InvalidOperationException());
        Assert.True(fixture.Provider.CanGetSeries(new Uri("https://" + host + book)));
        Assert.True(fixture.Provider.IsSeriesUrl(new Uri("http://www." + host + series)));
        Assert.False(fixture.Provider.IsSeriesUrl(new Uri("https://" + host + book)));
        foreach (var url in new[] { "https://outside.test" + series, "https://" + host + ":444" + series, "https://user:pass@" + host + series, "ftp://" + host + series })
            Assert.False(fixture.Provider.CanGetSeries(new Uri(url)));
        Assert.Empty(fixture.Requests);
    }

    [Theory]
    [InlineData("bookriver.ru", "/book/test", "<h1 itemprop='name'>Книга</h1><div class='BookCycle__SCBookCycle-test'><a href='/series/test/cycle'>Цикл</a></div>", "/series/test/cycle")]
    [InlineData("litgorod.ru", "/books/view/12", "<div class='b-book_item__content'><div class='b-book_item__cycle'><a href='/@3/cycle/45'>Цикл</a></div></div>", "/@3/cycle/45")]
    [InlineData("topliba.com", "/books/12", "<div class='book-details'><div class='book-series'><a href='/series/45'>Цикл</a></div></div>", "/series/45")]
    [InlineData("litlife.club", "/books/12", "<main><div class='card-body'><a class='sequence' href='/sequences/45'>Цикл</a></div></main>", "/sequences/45")]
    [InlineData("readli.net", "/test/", "<div class='book-info'><a class='book-info__link' href='/serie/45/'>Цикл</a></div>", "/serie/45/")]
    public async Task FindsSeriesFromBookMetadataOnly(string host, string book, string metadata, string series)
    {
        using var fixture = new Fixture(host, _ => Html("<html><body>" + metadata + "<aside><a href='" + series.Replace("45", "99") + "'>Чужая рекомендация</a></aside></body></html>"));
        var result = await fixture.Provider.FindSeriesAsync(new Uri("https://" + host + book));
        Assert.Equal(series, Assert.Single(result).Url.AbsolutePath);
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task ReadliDoesNotMistakeRecommendationSeriesForBooksOwnSeries()
    {
        using var fixture = new Fixture("readli.net", _ => Html("<div class='book-info'>Одиночная книга</div><article class='book'><a class='book-info__link' href='/serie/45/'>Другая серия</a></article>"));
        Assert.Empty(await fixture.Provider.FindSeriesAsync(new Uri("https://readli.net/standalone/")));
    }

    [Fact]
    public async Task ReadliReadsEveryPageAndOrdersBySeriesNumber()
    {
        using var fixture = new Fixture("readli.net", path => Html(path switch
        {
            "/serie/45/" => ReadliPage(ReadliBook("third", "3") + ReadliBook("first", "1"), "<ul class='pagination'><li><a href='/serie/45/page/2/'>2</a></li><li><a href='/serie/45/page/2/'> &gt; </a></li></ul>"),
            "/serie/45/page/2/" => ReadliPage(ReadliBook("second", "2"), "<ul class='pagination'><li><a href='/serie/45/'>1</a></li></ul>"),
            _ => throw new InvalidOperationException(path)
        }));
        var result = await fixture.Provider.GetSeriesAsync(new Uri("https://readli.net/serie/45/page/2/?utm_source=test"));
        Assert.True(result.IsComplete);
        Assert.Equal(new[] { "/first/", "/second/", "/third/" }, result.Books.Select(x => x.Url.AbsolutePath));
        Assert.Equal(2, fixture.Requests.Count);
        Assert.Empty(result.Warnings);
    }

    [Theory]
    [InlineData("<a rel='next' href='/serie/45/'>Далее</a>")]
    [InlineData("<a rel='next' href='https://outside.test/serie/45/page/2/'>Далее</a>")]
    [InlineData("<ul class='pagination'><li><a href='/serie/99/page/2/'>2</a></li></ul>")]
    [InlineData("<ul class='pagination'><li><a href='/serie/45/page/3/'>3</a></li></ul>")]
    public async Task BrokenPagingNeverReturnsPartialSuccess(string pager)
    {
        using var fixture = new Fixture("readli.net", _ => Html(ReadliPage(ReadliBook("one", "1"), pager)));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.GetSeriesAsync(new Uri("https://readli.net/serie/45/")));
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task DuplicatePageWithoutNewBooksIsRejected()
    {
        using var fixture = new Fixture("readli.net", path => Html(ReadliPage(ReadliBook("one", "1"), path.EndsWith("/2/") ? "" : "<a rel='next' href='/serie/45/page/2/'>Далее</a>")));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.GetSeriesAsync(new Uri("https://readli.net/serie/45/")));
    }

    [Fact]
    public async Task DisappearingPagerCannotHidePreviouslyDeclaredLastPage()
    {
        using var fixture = new Fixture("readli.net", path => Html(path == "/serie/45/"
            ? ReadliPage(ReadliBook("one", "1"), "<ul class='pagination'><li><a href='/serie/45/page/2/'>2</a></li><li><a href='/serie/45/page/3/'>3</a></li></ul>")
            : ReadliPage(ReadliBook("two", "2"))));

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.GetSeriesAsync(new Uri("https://readli.net/serie/45/")));

        Assert.Equal(2, fixture.Requests.Count);
    }

    [Theory]
    [InlineData("topliba.com", "/series/45", "<div class='book-item'><a class='book-title' href='/books/2'>Вторая</a><div class='book-series'><a href='/series/45'>Серия</a> (#2)</div></div><div class='book-item'><a class='book-title' href='/books/1'>Первая</a><div class='book-series'><a href='/series/45'>Серия</a> (#1)</div></div>")]
    [InlineData("litlife.club", "/sequences/45", "<tr><td>2</td><td><h3><a href='/books/2'>Вторая</a></h3></td></tr><tr><td>1</td><td><h3><a href='/books/1'>Первая</a></h3></td></tr>")]
    public async Task CatalogsSortExplicitNumbers(string host, string path, string html)
    {
        using var fixture = new Fixture(host, _ => Html(host == "topliba.com" ? ToplibaPage(html) : LitlifePage(html)));
        var result = await fixture.Provider.GetSeriesAsync(new Uri("https://" + host + path));
        Assert.Equal(new[] { "1", "2" }, result.Books.Select(x => x.NumberLabel));
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task LitgorodPreservesUnnumberedOrderAndWarnsWithoutIncludingOtherCycles()
    {
        using var fixture = new Fixture("litgorod.ru", _ => Html(LitgorodPage(LitgorodBook(3) + LitgorodBook(1)) + LitgorodBook(9, 99)));
        var result = await fixture.Provider.GetSeriesAsync(new Uri("https://litgorod.ru/@3/cycle/45"));
        Assert.Equal(new[] { "/books/view/3", "/books/view/1" }, result.Books.Select(x => x.Url.AbsolutePath));
        Assert.Single(result.Warnings);
    }

    [Theory]
    [InlineData("topliba.com", "/series/45")]
    [InlineData("litgorod.ru", "/@3/cycle/45")]
    [InlineData("litlife.club", "/sequences/45")]
    [InlineData("readli.net", "/serie/45/")]
    public async Task UnknownMainRowCannotBeSilentlyRemovedFromCompleteSeries(string host, string path)
    {
        var page = host switch
        {
            "topliba.com" => ToplibaPage(ToplibaBook(1) + "<div class='book-item'><span>Вторая книга без распознанной ссылки</span></div>"),
            "litgorod.ru" => LitgorodPage(LitgorodBook(1) + "<li><span>Вторая книга без распознанной ссылки</span></li>"),
            "litlife.club" => LitlifePage("<tr><td>1</td><td><h3><a href='/books/1'>Книга</a></h3></td></tr><tr><td>2</td><td>Книга без ссылки</td></tr>"),
            _ => ReadliPage(ReadliBook("one", "1") + "<li class='author'><article class='book'>Книга без ссылки</article></li>")
        };
        using var fixture = new Fixture(host, _ => Html(page));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.GetSeriesAsync(new Uri("https://" + host + path)));
    }

    [Theory]
    [InlineData("topliba.com", "/series/45")]
    [InlineData("litgorod.ru", "/@3/cycle/45")]
    [InlineData("readli.net", "/serie/45/")]
    public async Task MissingMembershipInMainRowCannotBecomePartialSuccess(string host, string path)
    {
        var page = host switch
        {
            "topliba.com" => ToplibaPage(ToplibaBook(1) + "<div class='book-item'><a class='book-title' href='/books/2'>Вторая</a></div>"),
            "litgorod.ru" => LitgorodPage(LitgorodBook(1) + "<li><div class='b-book_item__content'><div class='b-book_item__name'><a href='/books/view/2'>Вторая</a></div></div></li>"),
            _ => ReadliPage(ReadliBook("one", "1") + "<li class='author'><article class='book'><h4 class='book__title'><a class='book__link' href='/second/'>Вторая</a></h4></article></li>")
        };
        using var fixture = new Fixture(host, _ => Html(page));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.GetSeriesAsync(new Uri("https://" + host + path)));
    }

    [Fact]
    public async Task WrongCycleInsideMainListIsAnErrorRatherThanAnIgnoredRecommendation()
    {
        using var fixture = new Fixture("litgorod.ru", _ => Html(LitgorodPage(LitgorodBook(1) + LitgorodBook(2, 99))));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.GetSeriesAsync(new Uri("https://litgorod.ru/@3/cycle/45")));
    }

    [Fact]
    public async Task RecommendationFromSameCycleOutsideMainContainerIsIgnored()
    {
        using var fixture = new Fixture("topliba.com", _ => Html(ToplibaPage(ToplibaBook(1)) + "<aside>" + ToplibaBook(2) + "</aside>"));
        var result = await fixture.Provider.GetSeriesAsync(new Uri("https://topliba.com/series/45"));
        Assert.Equal("/books/1", Assert.Single(result.Books).Url.AbsolutePath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DuplicateBookWithinOrAcrossPagesFailsEvenWhenOtherBooksAreNew(bool acrossPages)
    {
        using var fixture = new Fixture("readli.net", path => Html(!acrossPages
            ? ReadliPage(ReadliBook("one", "1") + ReadliBook("one", "1") + ReadliBook("two", "2"))
            : path == "/serie/45/"
                ? ReadliPage(ReadliBook("one", "1"), "<a rel='next' href='/serie/45/page/2/'>Далее</a>")
                : ReadliPage(ReadliBook("one", "1") + ReadliBook("two", "2"))));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.GetSeriesAsync(new Uri("https://readli.net/serie/45/")));
        Assert.Equal(acrossPages ? 2 : 1, fixture.Requests.Count);
    }

    [Fact]
    public async Task MultipleLinksWithinOneCardDoNotCountAsDuplicateBooks()
    {
        var row = ReadliBook("one", "1").Replace("<article class='book'>", "<article class='book'><a class='cover' href='/one/'>Обложка</a>");
        using var fixture = new Fixture("readli.net", _ => Html(ReadliPage(row)));
        Assert.Single((await fixture.Provider.GetSeriesAsync(new Uri("https://readli.net/serie/45/"))).Books);
    }

    [Fact]
    public async Task ToplibaNumberBelongsToChosenSeriesRatherThanFirstSeriesInSameParent()
    {
        var row = "<div class='book-item'><a class='book-title' href='/books/1'>Книга</a><div class='book-series'><a href='/series/99'>Другой цикл</a> (#3), <a href='/series/45'>Выбранный цикл</a><span> (#12)</span></div></div>";
        using var fixture = new Fixture("topliba.com", _ => Html(ToplibaPage(row)));
        var result = await fixture.Provider.GetSeriesAsync(new Uri("https://topliba.com/series/45"));
        Assert.Equal("12", Assert.Single(result.Books).NumberLabel);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task ToplibaMissingNumberDoesNotBorrowPreviousOrNextSeriesNumber()
    {
        var row = "<div class='book-item'><a class='book-title' href='/books/1'>Книга</a><div class='book-series'><a href='/series/99'>Другой цикл</a> (#3), <a href='/series/45'>Выбранный цикл</a>, <a href='/series/98'>Следующий цикл</a> (#7)</div></div>";
        using var fixture = new Fixture("topliba.com", _ => Html(ToplibaPage(row)));
        var result = await fixture.Provider.GetSeriesAsync(new Uri("https://topliba.com/series/45"));
        Assert.Null(Assert.Single(result.Books).NumberLabel);
        Assert.Single(result.Warnings);
    }

    [Fact]
    public async Task BookRiverUsesFullEmbeddedCycleAndChecksMembershipAndCount()
    {
        using var fixture = new Fixture("bookriver.ru", _ => Html(BookRiverPage(2, 45)));
        var result = await fixture.Provider.GetSeriesAsync(new Uri("https://bookriver.ru/series/test/cycle"));
        Assert.Equal(2, result.ExpectedCount);
        Assert.Equal(new[] { "1", "2" }, result.Books.Select(x => x.NumberLabel));
        Assert.Equal("Автор", result.Books[0].Author);
    }

    [Theory]
    [InlineData(3, 45)]
    [InlineData(2, 99)]
    public async Task BookRiverRejectsTruncationOrWrongMembership(int count, int membership)
    {
        using var fixture = new Fixture("bookriver.ru", _ => Html(BookRiverPage(count, membership)));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.GetSeriesAsync(new Uri("https://bookriver.ru/series/test/cycle")));
    }

    [Fact]
    public async Task HttpErrorAndCancellationDoNotTurnIntoEmptySeries()
    {
        using var failed = new Fixture("readli.net", _ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => failed.Provider.GetSeriesAsync(new Uri("https://readli.net/serie/45/")));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        using var cancelled = new Fixture("readli.net", _ => throw new InvalidOperationException());
        cancelled.Config.CancellationToken = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.Provider.GetSeriesAsync(new Uri("https://readli.net/serie/45/")));
        Assert.Empty(cancelled.Requests);
    }

    private static string ReadliPage(string rows, string pager = "") => "<main><div class='genres__left'><h1 class='genre-category__title'>Все книги серии Тест</h1><ul class='authors__list_type-1'>" + rows + "</ul>" + pager + "</div></main>";
    private static string ReadliBook(string slug, string number) => $"<li class='author'><article class='book'><h4 class='book__title'><a class='book__link' href='/{slug}/'>Книга {slug}</a></h4><a class='book-info__link' href='/serie/45/'>Тест #{number}</a></article></li>";
    private static string ToplibaPage(string rows) => "<div class='container main'><h1>Серия</h1><div class='row grid'>" + rows + "</div></div>";
    private static string ToplibaBook(int id) => $"<div class='book-item'><a class='book-title' href='/books/{id}'>Книга {id}</a><div class='book-series'><a href='/series/45'>Серия</a> (#{id})</div></div>";
    private static string LitgorodPage(string rows) => "<main><h1>Цикл</h1><div class='b-book_list'><ul>" + rows + "</ul></div></main>";
    private static string LitgorodBook(int id, int cycle = 45) => $"<li><div class='b-book_item__content'><div class='b-book_item__name'><a href='/books/view/{id}'>Книга {id}</a></div><div class='b-book_item__cycle'><a href='/@3/cycle/{cycle}'>Цикл</a></div></div></li>";
    private static string LitlifePage(string rows) => "<main><div class='sequence'><h2 class='h5'>Серия : Тест</h2><div id='books'><table class='table'><thead><tr><th>№</th><th>Название</th></tr></thead><tbody>" + rows + "</tbody></table></div></div></main>";
    private static string BookRiverPage(int count, int membership) => "<script id='__NEXT_DATA__' type='application/json'>" + JsonSerializer.Serialize(new
    {
        props = new { pageProps = new { state = new { cycle = new { currentCycle = new
        {
            id = 45, name = "Цикл", slug = "cycle", numbersOfBooks = count,
            books = new[] { 2, 1 }.Select(number => new { name = "Книга " + number, slug = "book-" + number,
                cycle = new { id = membership, numInCycle = number }, authors = new[] { new { name = "Автор" } } }).ToArray()
        } } } } }
    }) + "</script>";
    private static HttpResponseMessage Html(string html) => new(HttpStatusCode.OK) { Content = new StringContent(html) };
    private sealed class Fixture : IDisposable
    {
        public readonly List<string> Requests = [];
        public BookGetterConfig Config { get; }
        public GetterBase Getter { get; }
        public IBookSeriesProvider Provider { get; }
        public Fixture(string host, Func<string, HttpResponseMessage> respond)
        {
            Config = AfAuditSupport.Config(new AfAuditSupport.Handler(request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(host, request.RequestUri.Host);
                Assert.Null(request.Headers.Authorization);
                Assert.False(request.Headers.Contains("Cookie"));
                Requests.Add(request.RequestUri.PathAndQuery);
                return respond(request.RequestUri.PathAndQuery);
            }));
            Getter = host switch
            {
                "bookriver.ru" => new BookriverGetter(Config), "litgorod.ru" => new LitgorodGetter(Config),
                "topliba.com" => new TopLibaGetter(Config), "litlife.club" => new LitLifeGetter(Config),
                _ => new ReadliGetter(Config)
            };
            Provider = BookSeriesProviders.Create(Getter, Config);
        }
        public void Dispose() => Getter.Dispose();
    }
}
