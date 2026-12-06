using System.Net;
using System.Text.Json;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.ExternalServices.Fb2Top.Getters;
using Elib2Ebook.ExternalServices.Litmarket;
using Elib2Ebook.ExternalServices.Prodaman;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class AdditionalHtmlSeriesTests
{
    [Theory]
    [InlineData("fb2.top", "/book-title-123", "/series/123")]
    [InlineData("ladylib.top", "/book-title-123", "/series/123")]
    [InlineData("prodaman.ru", "/Author/books/Title", "/Author/series/Cycle")]
    [InlineData("litmarket.ru", "/books/title", "/author-p123/cycles/title")]
    public void CapabilitiesRecognizeOnlySafeBookAndConcreteSeriesLinks(string host, string book, string series)
    {
        using var fixture = new Fixture(host, _ => throw new InvalidOperationException("No request expected"));
        Assert.True(fixture.Provider.CanGetSeries(new("https://" + host + book)));
        Assert.True(fixture.Provider.IsSeriesUrl(new("https://" + host + series)));
        Assert.False(fixture.Provider.IsSeriesUrl(new("https://" + host + book)));
        Assert.False(fixture.Provider.CanGetSeries(new("https://" + host + "/")));
        Assert.False(fixture.Provider.CanGetSeries(new("https://" + host + ".example" + book)));
        Assert.False(fixture.Provider.CanGetSeries(new("https://user:password@" + host + book)));
        Assert.False(fixture.Provider.CanGetSeries(new("https://" + host + ":8443" + book)));
        Assert.Empty(fixture.Requests);
    }

    [Theory]
    [InlineData("fb2.top")]
    [InlineData("ladylib.top")]
    public async Task Fb2FamilyDiscoversOnlyCardSeriesAndDeduplicatesLinks(string host)
    {
        using var fixture = new Fixture(host, _ => Html(BookPage(host, "/title-123", """
            <a href='/series/999'>Меню</a>
            <div class='info-row'>Входит в серию:
              <a href='/series/123'>Наш цикл</a><a href='/series/123'>Наш цикл</a>
            </div>
            """)));
        var link = Assert.Single(await fixture.Provider.FindSeriesAsync(new("https://" + host + "/title-123")));
        Assert.Equal("Наш цикл", link.Title);
        Assert.Equal("https://" + host + "/series/123", link.Url.AbsoluteUri);
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task LadyLibTitleInAdjacentColumnIsAcceptedOnlyWithinSameBookScope()
    {
        const string page = """
            <link rel='canonical' href='https://ladylib.top/imperiya-iskr-2-898620'>
            <div class='container-fluid main-container mt-2' itemscope itemtype='http://schema.org/Book'>
              <div class='row'><div class='col-12'><h1 class='book-title' itemprop='name'>Империя искр 2</h1></div></div>
              <div class='row'><div class='book-info'><div class='book-info-body'>
                <div class='info-row'>Входит в серию: <a href='/series/114694'>Княжна Вяземская</a></div>
              </div></div></div>
            </div>
            """;
        using var fixture = new Fixture("ladylib.top", _ => Html(page));
        var series = Assert.Single(await fixture.Provider.FindSeriesAsync(new("https://ladylib.top/imperiya-iskr-2-898620")));
        Assert.Equal("Княжна Вяземская", series.Title);
        Assert.Equal("https://ladylib.top/series/114694", series.Url.AbsoluteUri);
    }

    [Fact]
    public async Task LadyLibUnrelatedHeadingOutsideBookScopeCannotValidateMissingCard()
    {
        using var fixture = new Fixture("ladylib.top", _ => Html("""
            <link rel='canonical' href='https://ladylib.top/title-123'>
            <h1 class='book-title' itemprop='name'>Войдите на сайт</h1>
            <div class='main-container'><div class='book-info-body'></div></div>
            """));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.FindSeriesAsync(new("https://ladylib.top/title-123")));
    }

    [Theory]
    [InlineData("fb2.top")]
    [InlineData("ladylib.top")]
    public async Task Fb2FamilyPreservesSiteOrderWithoutInventingNumbersFromTitles(string host)
    {
        using var fixture = new Fixture(host, _ => Html(Fb2Page("""
            <li><a href='/volume-4-444'>Книга. Том 4</a> - Автор (2026)</li>
            <li><a href='/volume-1-111'>Книга. Том 1</a> - Автор</li>
            """)));
        var series = await fixture.Provider.GetSeriesAsync(new("https://" + host + "/series/123"));
        Assert.True(series.IsComplete);
        Assert.Equal("Наш цикл", series.Series.Title);
        Assert.Equal(new[] { "Книга. Том 4", "Книга. Том 1" }, series.Books.Select(book => book.Title));
        Assert.All(series.Books, book => { Assert.Null(book.NumberLabel); Assert.Equal("Автор", book.Author); });
        Assert.Single(series.Warnings);
        Assert.Single(fixture.Requests);
    }

    [Theory]
    [InlineData("<div><a href='/title-1'>Неподтверждённая книга</a></div>")]
    [InlineData("<div class='borderfull'><h1>Проверка браузера</h1><ul></ul></div>")]
    [InlineData("<div class='borderfull'><h1>Серия книг «Цикл»</h1><ul><li>Нет ссылки</li></ul></div>")]
    public async Task MissingOrChangedFb2MarkupIsNotAnEmptySuccessfulSeries(string html)
    {
        using var fixture = new Fixture("fb2.top", _ => Html(html));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.GetSeriesAsync(new("https://fb2.top/series/123")));
    }

    [Fact]
    public async Task ChangedFb2RowCannotBeSilentlySkippedAlongsideValidRows()
    {
        using var fixture = new Fixture("fb2.top", _ => Html(Fb2Page(
            "<li><a href='/title-1'>Первая</a></li><div><a href='/title-2'>Вторая</a></div>")));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.GetSeriesAsync(new("https://fb2.top/series/123")));
    }

    [Theory]
    [InlineData("<a rel='next' href='?page=2'>Далее</a>")]
    [InlineData("<div class='pagination'><a href='?page=2'>2</a></div>")]
    [InlineData("<a href='https://other.example/series/123?page=2'>Следующая</a>")]
    [InlineData("<div data-next-page='2'></div>")]
    public async Task UnconfirmedPaginationRejectsPartialHtmlInsteadOfFollowingGuessedLinks(string continuation)
    {
        using var fixture = new Fixture("fb2.top", _ => Html(Fb2Page("<li><a href='/title-1'>Книга</a></li>") + continuation));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.GetSeriesAsync(new("https://fb2.top/series/123")));
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task ProdamanFindIgnoresAuthorAllCyclesIndexAndSidebar()
    {
        using var fixture = new Fixture("prodaman.ru", _ => Html(BookPage("prodaman.ru", "/Author/books/Title", """
            <p class='blog-info'>Цикл: <a href='/Author/series/Cycle'>Цикл</a></p>
            <ul class='account-menu'><li><a href='/Author/series'>Циклы произведений</a></li></ul>
            """) + """
            <div class='sam-right'><p class='blog-info'><a href='/Other/series/Other'>Чужой</a></p></div>
            """));
        var link = Assert.Single(await fixture.Provider.FindSeriesAsync(new("https://prodaman.ru/Author/books/Title")));
        Assert.Equal("https://prodaman.ru/Author/series/Cycle", link.Url.AbsoluteUri);
        Assert.False(fixture.Provider.IsSeriesUrl(new("https://prodaman.ru/Author/series?random=1")));
    }

    [Fact]
    public async Task ProdamanReadsCycleCardsAndDoesNotFollowPreviousOrNextCycle()
    {
        using var fixture = new Fixture("prodaman.ru", _ => Html(ProdamanPage(
            ProdamanBook("One", "Первая") + ProdamanBook("Bonus", "Бонус")) +
            "<div class='sam-right'>" + ProdamanBook("Advertisement", "Реклама") + "</div>"));
        var series = await fixture.Provider.GetSeriesAsync(new("https://prodaman.ru/Author/series/Cycle"));
        Assert.True(series.IsComplete);
        Assert.Equal("Цикл", series.Series.Title);
        Assert.Equal(new[] { "Первая", "Бонус" }, series.Books.Select(book => book.Title));
        Assert.All(series.Books, book => Assert.Equal("Автор", book.Author));
        Assert.Single(series.Warnings);
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task ProdamanCardWithoutCycleMembershipCannotBeSilentlyAccepted()
    {
        using var fixture = new Fixture("prodaman.ru", _ => Html(ProdamanPage(
            "<div class='ui-single-block-a ui-table-grid'><div class='basic-products-list-item'><p class='blog-title'><a href='/Author/books/One'>Книга</a></p></div></div>")));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.GetSeriesAsync(new("https://prodaman.ru/Author/series/Cycle")));
    }

    [Fact]
    public async Task ProdamanWrongCycleInsideListCannotBeSilentlySkipped()
    {
        using var fixture = new Fixture("prodaman.ru", _ => Html(ProdamanPage(
            ProdamanBook("One", "Первая") + ProdamanBook("Other", "Чужая книга", "/Author/series/Other"))));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.GetSeriesAsync(new("https://prodaman.ru/Author/series/Cycle")));
    }

    [Fact]
    public async Task ChangedProdamanRowCannotBeSilentlySkippedAlongsideValidCards()
    {
        using var fixture = new Fixture("prodaman.ru", _ => Html(ProdamanPage(
            ProdamanBook("One", "Первая") + "<div class='ui-single-block-a ui-table-grid'><div class='changed-card'>Вторая</div></div>")));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.GetSeriesAsync(new("https://prodaman.ru/Author/series/Cycle")));
    }

    [Fact]
    public async Task LitmarketCardUsesSeriesNameWithoutTheCurrentBookPositionSuffix()
    {
        using var fixture = new Fixture("litmarket.ru", _ => Html(BookPage("litmarket.ru", "/books/title", """
            <div class='card-cycle'><a href='/author-p123/cycles/cycle'>
            <span itemprop='name'>Цикл</span><meta itemprop='position' content='2'><span>#2</span>
            </a></div><div class='card-cycle'></div>
            """)));
        var link = Assert.Single(await fixture.Provider.FindSeriesAsync(new("https://litmarket.ru/books/title")));
        Assert.Equal("Цикл", link.Title);
        Assert.Equal("https://litmarket.ru/author-p123/cycles/cycle", link.Url.AbsoluteUri);
    }

    [Theory]
    [InlineData("fb2.top", "/title-123")]
    [InlineData("ladylib.top", "/title-123")]
    [InlineData("prodaman.ru", "/Author/books/Title")]
    [InlineData("litmarket.ru", "/books/title")]
    public async Task OnlyVerifiedBookCardMayReportNoSeries(string host, string path)
    {
        using var fixture = new Fixture(host, _ => Html(BookPage(host, path, "<p>Описание книги без цикла</p>")));
        Assert.Empty(await fixture.Provider.FindSeriesAsync(new("https://" + host + path)));
    }

    [Theory]
    [InlineData("fb2.top", "/title-123")]
    [InlineData("ladylib.top", "/title-123")]
    [InlineData("prodaman.ru", "/Author/books/Title")]
    [InlineData("litmarket.ru", "/books/title")]
    public async Task LoginOrCaptchaAtBookUrlCannotReportNoSeries(string host, string path)
    {
        var html = $"<link rel='canonical' href='https://{host}{path}'><h1>Проверка браузера / войдите в аккаунт</h1>";
        using var fixture = new Fixture(host, _ => Html(html));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.FindSeriesAsync(new("https://" + host + path)));
    }

    [Theory]
    [InlineData("fb2.top", "/title-123")]
    [InlineData("ladylib.top", "/title-123")]
    [InlineData("prodaman.ru", "/Author/books/Title")]
    [InlineData("litmarket.ru", "/books/title")]
    public async Task DifferentBookIdentityCannotReportNoSeries(string host, string path)
    {
        using var fixture = new Fixture(host, _ => Html(BookPage(host, path + "-other", "")));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.FindSeriesAsync(new("https://" + host + path)));
    }

    [Fact]
    public async Task LitmarketUsesCompleteEmbeddedBooksAndExplicitPositionsWithoutContentRequests()
    {
        var entries = new[] { LitmarketBook("last", 3), LitmarketBook("first", 1), LitmarketBook("middle", 2) };
        using var fixture = new Fixture("litmarket.ru", _ => Html(LitmarketPage(123, 3, entries)));
        var series = await fixture.Provider.GetSeriesAsync(new("https://litmarket.ru/author-p123/cycles/cycle"));
        Assert.True(series.IsComplete);
        Assert.Equal(3, series.ExpectedCount);
        Assert.Equal(new[] { "first", "middle", "last" }, series.Books.Select(book => book.Title));
        Assert.Equal(new[] { "1", "2", "3" }, series.Books.Select(book => book.NumberLabel));
        Assert.All(series.Books, book => Assert.Equal("Автор", book.Author));
        Assert.Empty(series.Warnings);
        Assert.Single(fixture.Requests);
    }

    [Theory]
    [InlineData(124, 1, false)]
    [InlineData(123, 2, false)]
    [InlineData(123, 2, true)]
    public async Task LitmarketMismatchedIdCountOrDuplicateCannotBecomeComplete(int id, int count, bool duplicate)
    {
        var entry = LitmarketBook("one", 1);
        using var fixture = new Fixture("litmarket.ru", _ => Html(LitmarketPage(id, count, duplicate ? [entry, entry] : [entry])));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.GetSeriesAsync(new("https://litmarket.ru/author-p123/cycles/cycle")));
    }

    [Theory]
    [InlineData("<div id='react-cycle-content' cycle-id='123'></div>")]
    [InlineData("<div id='react-cycle-content' cycle-id='123'></div><script>window.__INITIAL_DATA__ = {broken};</script>")]
    public async Task LitmarketMissingPublicDataIsNotAnEmptySuccessfulSeries(string html)
    {
        using var fixture = new Fixture("litmarket.ru", _ => Html(html));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.GetSeriesAsync(new("https://litmarket.ru/author-p123/cycles/cycle")));
    }

    [Fact]
    public async Task SeriesAboveBookLimitIsRejected()
    {
        var items = string.Concat(Enumerable.Range(1, BookSeriesLimits.MaximumBooks + 1)
            .Select(i => $"<li><a href='/title-{i}'>Книга {i}</a></li>"));
        using var fixture = new Fixture("fb2.top", _ => Html(Fb2Page(items)));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.GetSeriesAsync(new("https://fb2.top/series/123")));
    }

    [Theory]
    [InlineData("https://evil.example/title-1")]
    [InlineData("http://fb2.top/title-1")]
    [InlineData("https://user:password@fb2.top/title-1")]
    [InlineData("https://fb2.top:8443/title-1")]
    [InlineData("/series/2")]
    public async Task UnsafeBookLinksAreRejected(string href)
    {
        using var fixture = new Fixture("fb2.top", _ => Html(Fb2Page($"<li><a href='{href}'>Книга</a></li>")));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.GetSeriesAsync(new("https://fb2.top/series/123")));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    public async Task AccessAndRateLimitStatusesRemainVisibleAndAreNotRetried(int status)
    {
        using var fixture = new Fixture("fb2.top", _ => new((HttpStatusCode)status) { Content = new StringContent("blocked") });
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Provider.GetSeriesAsync(new("https://fb2.top/series/123")));
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task RedirectToLoginCannotBeParsedAsSeries()
    {
        using var fixture = new Fixture("fb2.top", request =>
        {
            request.RequestUri = new("https://fb2.top/login");
            return Html(Fb2Page("<li><a href='/title-1'>Книга</a></li>"));
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Provider.GetSeriesAsync(new("https://fb2.top/series/123")));
    }

    [Fact]
    public async Task CancellationBeforeLookupDoesNotSendRequest()
    {
        using var fixture = new Fixture("fb2.top", _ => throw new InvalidOperationException("No request expected"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        fixture.Config.CancellationToken = cancellation.Token;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Provider.GetSeriesAsync(new("https://fb2.top/series/123")));
        Assert.Empty(fixture.Requests);
    }

    private static HttpResponseMessage Html(string html) => new(HttpStatusCode.OK) { Content = new StringContent(html) };
    private static string BookPage(string host, string path, string body)
    {
        var start = host switch
        {
            "prodaman.ru" => "<div class='sam-center'>",
            "litmarket.ru" => "<article class='book-full-card' data-book-id='123'>",
            _ => "<div class='book-info-body'>"
        };
        var end = host == "litmarket.ru" ? "</article>" : "</div>";
        return $"<link rel='canonical' href='https://{host}{path}'>" + start + "<h1 itemprop='name'>Книга</h1>" + body + end;
    }
    private static string Fb2Page(string items) => "<div class='borderfull p-3'><div><h1>Серия книг «Наш цикл»</h1></div><ul>" + items + "</ul></div>";
    private static string ProdamanPage(string items) => """
        <h1>Автор » Циклы » Цикл</h1><div class='sam-center'><div class='sam-panel-form'>
        <div class='ui-body'><p class='navigation-bar'><a href='/Author/series/Previous'>« Предыдущий цикл</a>
        <a href='/Author/series/Next'>Следующий цикл »</a><a href='/Author/series'>К циклам</a></p>
        """ + items + "</div></div></div>";
    private static string ProdamanBook(string slug, string title, string cycle = "/Author/series/Cycle") => $"""
        <div class='ui-single-block-a ui-table-grid'><div class='basic-products-list-item'><div class='uii-block-b'>
        <p class='blog-title'><a href='/Author/books/{slug}'>{title}</a></p>
        <p class='under-title'><strong><a href='/Author'>Автор</a></strong></p>
        <p class='blog-info'>Цикл: <a href='{cycle}'>Цикл</a></p></div></div></div>
        """;
    private static object LitmarketBook(string name, int position) => new { name, url = "https://litmarket.ru/books/" + name, position };
    private static string LitmarketPage(int id, int count, object[] entries)
        => "<div id='react-cycle-content' cycle-id='123'></div><script>window.__INITIAL_DATA__ = " +
           JsonSerializer.Serialize(new { id, name = "Цикл", count_books = count, owner = new { name = "Автор" }, books = entries }) + ";</script>";

    private sealed class Fixture : IDisposable
    {
        public readonly BookGetterConfig Config;
        public readonly IBookSeriesProvider Provider;
        public List<string> Requests { get; } = [];
        public Fixture(string host, Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            Config = AfAuditSupport.Config(new AfAuditSupport.Handler(request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(host, request.RequestUri.Host);
                Assert.False(request.Headers.Contains("Authorization"));
                Assert.False(request.Headers.Contains("Cookie"));
                Requests.Add(request.RequestUri.AbsoluteUri);
                return respond(request);
            }), new Options { NoChapters = true, NoImage = true });
            GetterBase getter = host switch
            {
                "fb2.top" => new Fb2TopGetter(Config),
                "ladylib.top" => new LadyLibGetter(Config),
                "prodaman.ru" => new ProdamanGetter(Config),
                "litmarket.ru" => new LitmarketGetter(Config),
                _ => throw new ArgumentOutOfRangeException(nameof(host))
            };
            Provider = AdditionalHtmlBookSeriesProvider.Create(getter, Config);
            Assert.NotNull(Provider);
        }
        public void Dispose() => Config.Dispose();
    }
}
