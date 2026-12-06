using System.Net;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.ExternalServices.AuthorToday;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class AuthorTodaySeriesTests
{
    [Theory]
    [InlineData("https://author.today/work/12", true, false)]
    [InlineData("http://www.author.today/work/series/34?from=share", true, true)]
    [InlineData("https://author.today/work/series/0", false, false)]
    [InlineData("https://author.today/work/series/34/other", false, false)]
    [InlineData("https://outside.test/work/series/34", false, false)]
    [InlineData("https://author.today:444/work/series/34", false, false)]
    [InlineData("https://user:pass@author.today/work/series/34", false, false)]
    [InlineData("ftp://author.today/work/12", false, false)]
    public void RecognizesOnlySupportedBookAndSeriesAddresses(string url, bool accepted, bool series)
    {
        using var fixture = new Fixture(_ => throw new InvalidOperationException());
        Assert.Equal(accepted, fixture.Getter.CanGetSeries(new Uri(url)));
        Assert.Equal(series, fixture.Getter.IsSeriesUrl(new Uri(url)));
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task FindsOnlySeriesFromBookMetadataWithoutApiAuthorizationOrReadingChapters()
    {
        using var fixture = new Fixture(_ => Html("""
            <div class="book-meta-panel"><h1 class="book-title">Исходная книга</h1>
            <div>Цикл: <a href="/work/series/34">Цикл &amp; книги</a><span>#2</span></div>
            <a href="/work/series/34">Цикл &amp; книги</a></div>
            <aside><a href="/work/series/99">Чужая рекомендация</a></aside>
            """));

        var series = await fixture.Getter.FindSeriesAsync(new Uri("http://www.author.today/work/12?shared=1"));

        var only = Assert.Single(series);
        Assert.Equal("Цикл & книги", only.Title);
        Assert.Equal("https://author.today/work/series/34", only.Url.AbsoluteUri);
        Assert.Equal(new[] { "/work/12" }, fixture.Requests);
    }

    [Fact]
    public async Task ValidBookWithoutSeriesReturnsEmptyButLoginPageDoesNot()
    {
        using var book = new Fixture(_ => Html("<div class='book-meta-panel'><h1 class='book-title'>Одна книга</h1></div>"));
        Assert.Empty(await book.Getter.FindSeriesAsync(new Uri("https://author.today/work/12")));
        using var login = new Fixture(_ => Html("<h1>Проверка браузера</h1>"));
        await Assert.ThrowsAsync<InvalidDataException>(() => login.Getter.FindSeriesAsync(new Uri("https://author.today/work/12")));
    }

    [Fact]
    public async Task DirectSeriesResolvesRealTitleAndCanonicalUrl()
    {
        using var fixture = new Fixture(_ => Html(Page(Row(12, "1"))));

        var result = await fixture.Getter.FindSeriesAsync(new Uri("http://www.author.today/work/series/34?tracking=1"));

        var series = Assert.Single(result);
        Assert.Equal("Проверочный цикл", series.Title);
        Assert.Equal("https://author.today/work/series/34", series.Url.AbsoluteUri);
    }

    [Fact]
    public async Task ReadsObservedPaginationPreservingOrderAndExcludingRecommendations()
    {
        using var fixture = new Fixture(path => path switch
        {
            "/work/series/34" => Html(Page(Row(12, "1") + Row(13, "2"), "<a rel='next' href='?page=2'>Далее</a>")),
            "/work/series/34?page=2" => Html(Page(Row(14, "3"), "<ul class='pagination'><li><a href='?page=1'>1</a></li><li class='active'><span>2</span></li></ul>")),
            _ => throw new InvalidOperationException("Неожиданный запрос.")
        });

        var series = await fixture.Getter.GetSeriesAsync(new Uri("https://author.today/work/series/34?page=2"));

        Assert.True(series.IsComplete);
        Assert.Equal(3, series.ExpectedCount);
        Assert.Equal(new[] { "/work/12", "/work/13", "/work/14" }, series.Books.Select(book => book.Url.AbsolutePath));
        Assert.Equal(new[] { "1", "2", "3" }, series.Books.Select(book => book.NumberLabel));
        Assert.All(series.Books, book => Assert.Equal("Проверочный автор", book.Author));
        Assert.Equal(new[] { "/work/series/34", "/work/series/34?page=2" }, fixture.Requests);
    }

    [Fact]
    public async Task AudioEditionRemainsVisibleAsUnsupportedInsteadOfDisappearing()
    {
        using var fixture = new Fixture(_ => Html(Page(Row(12, "1") + Row(15, "2", "audiobook"))));

        var series = await fixture.Getter.GetSeriesAsync(new Uri("https://author.today/work/series/34"));

        Assert.Equal(2, series.Books.Count);
        Assert.Null(series.Books[0].UnsupportedReason);
        Assert.Equal("/audiobook/15", series.Books[1].Url.AbsolutePath);
        Assert.Contains("не поддерживается", series.Books[1].UnsupportedReason);
    }

    [Theory]
    [InlineData("https://outside.test/work/series/34?page=2")]
    [InlineData("/work/series/35?page=2")]
    [InlineData("/work/series/34?page=1")]
    [InlineData("/work/series/34?page=invalid")]
    public async Task InvalidNextPageFailsBeforeRequestingIt(string next)
    {
        using var fixture = new Fixture(_ => Html(Page(Row(12, "1"), $"<a rel='next' href='{next}'>Далее</a>")));

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Getter.GetSeriesAsync(new Uri("https://author.today/work/series/34")));

        Assert.Single(fixture.Requests);
    }

    [Theory]
    [InlineData("<a rel='next' href='?page=10'>Далее</a>")]
    [InlineData("<ul class='pagination'><li><a href='?page=10'>10</a></li></ul>")]
    public async Task MissingIntermediatePageCannotBeReportedAsCompleteSeries(string pager)
    {
        using var fixture = new Fixture(_ => Html(Page(Row(12, "1"), pager)));

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Getter.GetSeriesAsync(new Uri("https://author.today/work/series/34")));

        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task NumberedPaginationFollowsConsecutivePageBeforeLastPage()
    {
        using var fixture = new Fixture(path => path switch
        {
            "/work/series/34" => Html(Page(Row(12, "1"), "<ul class='pagination'><li><a href='?page=3'>3</a></li><li><a href='?page=2'>2</a></li></ul>")),
            "/work/series/34?page=2" => Html(Page(Row(13, "2"), "<ul class='pagination'><li><a href='?page=3'>3</a></li></ul>")),
            "/work/series/34?page=3" => Html(Page(Row(14, "3"))),
            _ => throw new InvalidOperationException("Пропущена промежуточная страница.")
        });

        var result = await fixture.Getter.GetSeriesAsync(new Uri("https://author.today/work/series/34"));

        Assert.Equal(3, result.Books.Count);
        Assert.Equal(new[] { "/work/series/34", "/work/series/34?page=2", "/work/series/34?page=3" }, fixture.Requests);
    }

    [Fact]
    public async Task PagerDisappearingBeforePreviouslyDeclaredLastPageIsNotComplete()
    {
        using var fixture = new Fixture(path => path == "/work/series/34"
            ? Html(Page(Row(12, "1"), "<ul class='pagination'><li><a href='?page=3'>3</a></li><li><a href='?page=2'>2</a></li></ul>"))
            : Html(Page(Row(13, "2"))));

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Getter.GetSeriesAsync(new Uri("https://author.today/work/series/34")));

        Assert.Equal(2, fixture.Requests.Count);
    }

    [Fact]
    public async Task RepeatedBooksOnNextPageAreNotReportedAsCompleteSeries()
    {
        using var fixture = new Fixture(path => Html(Page(Row(12, "1"), path.Contains('?') ? "" : "<a rel='next' href='?page=2'>Далее</a>")));

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Getter.GetSeriesAsync(new Uri("https://author.today/work/series/34")));

        Assert.Equal(2, fixture.Requests.Count);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(404)]
    public async Task LaterHttpFailureKeepsStatusInsteadOfReturningFirstPage(int status)
    {
        using var fixture = new Fixture(path => path.Contains('?') ? new HttpResponseMessage((HttpStatusCode)status)
            : Html(Page(Row(12, "1"), "<a rel='next' href='?page=2'>Далее</a>")));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Getter.GetSeriesAsync(new Uri("https://author.today/work/series/34")));

        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Equal(2, fixture.Requests.Count);
    }

    [Fact]
    public async Task TooManyBooksFailsWithoutTruncation()
    {
        using var fixture = new Fixture(_ => Html(Page(string.Concat(Enumerable.Range(1, BookSeriesLimits.MaximumBooks + 1).Select(id => Row(id, id.ToString()))))));

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Getter.GetSeriesAsync(new Uri("https://author.today/work/series/34")));
    }

    [Fact]
    public async Task TooManyPagesFailsWithoutFollowingPage101()
    {
        var page = 0;
        using var fixture = new Fixture(_ => { page++; return Html(Page(Row(page, page.ToString()), $"<a rel='next' href='?page={page + 1}'>Далее</a>")); });

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Getter.GetSeriesAsync(new Uri("https://author.today/work/series/34")));

        Assert.Equal(BookSeriesLimits.MaximumPages, fixture.Requests.Count);
    }

    [Fact]
    public async Task CancellationPreventsAnyRequest()
    {
        using var fixture = new Fixture(_ => throw new InvalidOperationException());
        fixture.Config.CancellationToken = new CancellationToken(true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Getter.GetSeriesAsync(new Uri("https://author.today/work/series/34")));

        Assert.Empty(fixture.Requests);
    }

    private static string Page(string rows, string pager = "") => $"<div class='panel'><h1 class='panel-heading'>Цикл &laquo;Проверочный цикл&raquo;</h1><div class='panel-body collection-work-list'>{rows}</div>{pager}</div><aside><a href='/work/9999'>Чужая рекомендация</a></aside>";
    private static string Row(int id, string number, string type = "work") => $"<div class='book-row wc-row'><div class='book-row-content'><div class='book-title'><span class='label-row-index'>{number}</span><a href='/{type}/{id}'>Книга {id}</a></div><div class='book-author'><a href='/u/test/works'>Проверочный автор</a></div></div></div>";
    private static HttpResponseMessage Html(string html) => new(HttpStatusCode.OK) { Content = new StringContent(html) };

    private sealed class Fixture : IDisposable
    {
        public readonly List<string> Requests = [];
        public BookGetterConfig Config { get; }
        public AuthorTodayGetter Getter { get; }
        public Fixture(Func<string, HttpResponseMessage> respond)
        {
            Config = AfAuditSupport.Config(new AfAuditSupport.Handler(request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("https", request.RequestUri.Scheme);
                Assert.Equal("author.today", request.RequestUri.Host);
                Assert.Null(request.Headers.Authorization);
                Assert.False(request.Headers.Contains("Cookie"));
                var path = request.RequestUri.PathAndQuery;
                Assert.Matches("^/work/(series/)?[0-9]+(\\?page=[0-9]+)?$", path);
                Requests.Add(path);
                return respond(path);
            }));
            Getter = new AuthorTodayGetter(Config);
        }
        public void Dispose() => Getter.Dispose();
    }
}
