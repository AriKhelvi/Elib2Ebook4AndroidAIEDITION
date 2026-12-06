using System.Net;
using System.Text;
using System.Text.Json;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.Litnet.Getters;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class LitnetSeriesProviderTests
{
    [Theory]
    [InlineData("litnet.com", "/ru/book/title-b640815", false)]
    [InlineData("litnet.com", "/book/640815", false)]
    [InlineData("litnet.com", "/ru/author-u1/novels?sort=cycles&scroll-to=Cycle", true)]
    [InlineData("booknet.com", "/es/book/title-b205760", false)]
    [InlineData("booknet.com", "/es/author-u1/cycles?cycle_id=23337", true)]
    [InlineData("booknet.ua", "/book/title-b453844", false)]
    [InlineData("booknet.ua", "/author-u1/cycles?cycle_id=33639", true)]
    public void RecognizesOnlyBookAndAuthorCycleRoutes(string host, string path, bool isSeries)
    {
        using var fixture = new Fixture(host, _ => throw new InvalidOperationException());
        var uri = new Uri("https://" + host + path);
        Assert.True(fixture.Getter.CanGetSeries(uri));
        Assert.Equal(isSeries, fixture.Getter.IsSeriesUrl(uri));
        Assert.Empty(fixture.Requests);
    }

    [Theory]
    [InlineData("https://outside.invalid/ru/book/title-b1")]
    [InlineData("https://litnet.com:444/ru/book/title-b1")]
    [InlineData("https://user:password@litnet.com/ru/book/title-b1")]
    [InlineData("ftp://litnet.com/ru/book/title-b1")]
    [InlineData("https://litnet.com/ru/author-u1/novels?sort=rating")]
    [InlineData("https://litnet.com/ru/author-u1")]
    public async Task UnsupportedAddressesDoNotMakeRequests(string address)
    {
        using var fixture = new Fixture("litnet.com", _ => throw new InvalidOperationException());
        var uri = new Uri(address);
        Assert.False(fixture.Getter.CanGetSeries(uri));
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Getter.FindSeriesAsync(uri));
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task LegacyLitnetDiscoversOnlyCurrentBookCycleAndExtractsThatCycleInOrder()
    {
        const string seriesPath = "/ru/maiya-maruk-u2799328/novels?sort=cycles&scroll-to=Марсианские+Хроники";
        var book = """
            <link rel="canonical" href="https://litnet.com/ru/book/v-obyatiyah-krasnoi-planety-b640815">
            <section><p><span class="meta-name">Цикл: </span>
            <a href="/ru/maiya-maruk-u2799328/novels?sort=cycles&amp;scroll-to=Марсианские+Хроники">Марсианские Хроники</a></p></section>
            <aside><a href="/ru/other-u3/novels?sort=cycles&amp;scroll-to=Чужой">Рекомендации</a></aside>
            """;
        var cycles = LegacyGroup("Рыжая Соня", 1, ("/ru/book/sonya-b1", "Чужая книга", "1")) +
                     LegacyGroup("Марсианские Хроники", 4,
                         ("/ru/book/v-obyatiyah-krasnoi-planety-b640815", "В объятиях красной планеты", "2"),
                         ("/ru/book/shibari-b267019", "Шибари", "1"),
                         ("/ru/book/nad-propastyu-1-b311846", "Над пропастью во лжи. Том 1", "3"),
                         ("/ru/book/nad-propastyu-2-b400591", "Над пропастью во лжи. Том 2", "4")) +
                     "<h3>Книги вне циклов</h3><div class='book-item'><h4 class='book-title'><a href='/ru/book/outside-b9'>Вне цикла</a></h4></div>";
        using var fixture = new Fixture("litnet.com", uri => Html(uri.AbsolutePath.Contains("/book/") ? book : cycles));

        var link = Assert.Single(await fixture.Getter.FindSeriesAsync(new Uri("https://litnet.com/ru/book/v-obyatiyah-krasnoi-planety-b640815")));
        Assert.Equal("Марсианские Хроники", link.Title);
        var result = await fixture.Getter.GetSeriesAsync(new Uri("https://litnet.com" + seriesPath));

        Assert.True(result.IsComplete);
        Assert.Equal(4, result.ExpectedCount);
        Assert.Equal(new[] { "Шибари", "В объятиях красной планеты", "Над пропастью во лжи. Том 1", "Над пропастью во лжи. Том 2" }, result.Books.Select(item => item.Title));
        Assert.All(result.Books, item => Assert.Equal("Автор", item.Author));
        Assert.Equal(2, fixture.Requests.Count);
        Assert.Empty(result.Warnings);
    }

    [Theory]
    [InlineData("booknet.com", "/es", "23337", "Amores adictivos", "libros")]
    [InlineData("booknet.ua", "", "33639", "Під Синім місяцем", "книги")]
    public async Task ModernBooknetUsesExplicitCycleIdAndIgnoresOtherCycles(string host, string locale, string id, string name, string countLabel)
    {
        var bookPath = locale + "/book/story-b1";
        var seriesPath = locale + "/author-u1/cycles?cycle_id=" + id;
        var book = $"<link rel='canonical' href='https://{host}{bookPath}'><div class='bn_book__cycles-more'>" +
                   $"<a href='{seriesPath}'>Серия (2 книги)</a><div class='bn_book__cycles-more-description'>“{name}”</div></div>";
        var catalog = ModernGroup(id, name, 2, countLabel, (locale + "/book/story-b1", "Первая", "1"), (locale + "/book/second-b2", "Вторая", "2")) +
                      ModernGroup("999", "Другой цикл", 1, countLabel, (locale + "/book/other-b3", "Чужая", "1"));
        using var fixture = new Fixture(host, uri => Html(uri.AbsolutePath == bookPath ? book : catalog));

        var link = Assert.Single(await fixture.Getter.FindSeriesAsync(new Uri("https://" + host + bookPath)));
        Assert.Equal(name, link.Title);
        var result = await fixture.Getter.GetSeriesAsync(link.Url);

        Assert.True(result.IsComplete);
        Assert.Equal(2, result.ExpectedCount);
        Assert.Equal(new[] { "Первая", "Вторая" }, result.Books.Select(item => item.Title));
        Assert.Equal(2, fixture.Requests.Count);
    }

    [Fact]
    public async Task AngularLitnetUsesExplicitCurrentCardCycleLinkAndIgnoresRecommendations()
    {
        const string bookUrl = "https://litnet.com/ru/book/v-obyatiyah-krasnoi-planety-b640815";
        const string cycleUrl = "https://litnet.com/ru/maiya-maruk-u2799328/novels?sort=cycles&scroll-to=Марсианские%20Хроники";
        var html = AngularCard("640815", bookUrl, "Марсианские Хроники", cycleUrl);
        var catalog = LegacyGroup("Другой цикл", 1, ("/ru/book/other-b3", "Чужая книга", "1")) +
                      LegacyGroup("Марсианские Хроники", 2,
                          ("/ru/book/v-obyatiyah-krasnoi-planety-b640815", "В объятиях красной планеты", "2"),
                          ("/ru/book/shibari-b267019", "Шибари", "1"));
        using var fixture = new Fixture("litnet.com", uri => Html(uri.AbsolutePath.Contains("/book/") ? html : catalog));

        var link = Assert.Single(await fixture.Getter.FindSeriesAsync(new Uri(bookUrl)));
        Assert.Equal("Марсианские Хроники", link.Title);
        Assert.Equal(new Uri(cycleUrl), link.Url);
        var result = await fixture.Getter.GetSeriesAsync(link.Url);

        Assert.True(result.IsComplete);
        Assert.Equal(new[] { "Шибари", "В объятиях красной планеты" }, result.Books.Select(item => item.Title));
        Assert.Equal(2, fixture.Requests.Count);
    }

    [Theory]
    [InlineData("2", "https://litnet.com/ru/book/book-b640815", "https://litnet.com/ru/author-u1/novels?sort=cycles&scroll-to=Cycle")]
    [InlineData("640815", "https://litnet.com/ru/book/other-b2", "https://litnet.com/ru/author-u1/novels?sort=cycles&scroll-to=Cycle")]
    [InlineData("640815", "https://outside.invalid/ru/book/book-b640815", "https://litnet.com/ru/author-u1/novels?sort=cycles&scroll-to=Cycle")]
    [InlineData("640815", "https://litnet.com/ru/book/book-b640815", "https://outside.invalid/ru/author-u1/novels?sort=cycles&scroll-to=Cycle")]
    [InlineData("640815", "https://litnet.com/ru/book/book-b640815", "https://litnet.com/ru/author-u1/novels?sort=cycles")]
    [InlineData("640815", "https://litnet.com/ru/book/book-b640815", "https://litnet.com/ru/book/other-b2")]
    public async Task AngularStateMustIdentifyCurrentBookAndExplicitSelectedCycle(string id, string bookUrl, string cycleUrl)
    {
        using var fixture = new Fixture("litnet.com", _ => Html(AngularCard(id, bookUrl, "Cycle", cycleUrl)));

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Getter.FindSeriesAsync(new Uri("https://litnet.com/ru/book/book-b640815")));

        Assert.Single(fixture.Requests);
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("{}")]
    [InlineData("{\"get-book-page-widgets-640815\":{\"cycle\":{\"name\":\"Recommendation\",\"link\":\"https://litnet.com/ru/author-u1/novels?sort=cycles&scroll-to=Recommendation\"}}}")]
    public async Task AngularStateCannotUseUnrelatedOrMalformedObjects(string state)
    {
        using var fixture = new Fixture("litnet.com", _ => Html(
            "<div class='view-book-page-header-desktop'><p class='view-book-page-header-desktop__cycle'>В цикле: Cycle</p></div>" +
            $"<script id='ng-state' type='application/json'>{state}</script>"));

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Getter.FindSeriesAsync(new Uri("https://litnet.com/ru/book/book-b640815")));

        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task AuthorCatalogOffersSeparateChoicesAndCannotBeDownloadedAsOneCycle()
    {
        var html = ModernGroup("1", "Первый цикл", 1, "книга", ("/book/one-b1", "Первая", "1")) +
                   ModernGroup("2", "Второй цикл", 1, "книга", ("/book/two-b2", "Вторая", "1"));
        using var fixture = new Fixture("booknet.ua", _ => Html(html));
        var uri = new Uri("https://booknet.ua/author-u1/cycles");

        var choices = await fixture.Getter.FindSeriesAsync(uri);

        Assert.Equal(2, choices.Count);
        Assert.Equal(new[] { "?cycle_id=1", "?cycle_id=2" }, choices.Select(item => item.Url.Query));
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Getter.GetSeriesAsync(uri));
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task IncompleteCycleIsNeverClaimedComplete()
    {
        using var fixture = new Fixture("booknet.ua", _ => Html(ModernGroup("1", "Цикл", 3, "книги",
            ("/book/one-b1", "Первая", "1"), ("/book/two-b2", "Вторая", "2"))));
        var result = await fixture.Getter.GetSeriesAsync(new Uri("https://booknet.ua/author-u1/cycles?cycle_id=1"));
        Assert.False(result.IsComplete);
        Assert.Equal(3, result.ExpectedCount);
        Assert.Equal(2, result.Books.Count);
        Assert.Contains(result.Warnings, warning => warning.Contains("Полный состав не подтверждён"));
    }

    [Fact]
    public async Task ExplicitNextPageIsFollowedWithinSameAuthorAndSelectedCycle()
    {
        const string path = "/ru/author-u1/novels?sort=cycles&scroll-to=Alpha";
        using var fixture = new Fixture("litnet.com", uri => Html(uri.Query.Contains("page=2")
            ? LegacyGroup("Alpha", 3, ("/ru/book/two-b2", "Вторая", "2"), ("/ru/book/three-b3", "Третья", "3"))
            : LegacyGroup("Alpha", 3, ("/ru/book/one-b1", "Первая", "1")) +
              "<ul class='pagination'><li class='next'><a href='/ru/author-u1/novels?sort=cycles&amp;scroll-to=Alpha&amp;page=2'>Далее</a></li></ul>"));

        var result = await fixture.Getter.GetSeriesAsync(new Uri("https://litnet.com" + path));

        Assert.True(result.IsComplete);
        Assert.Equal(3, result.Books.Count);
        Assert.Equal(2, fixture.Requests.Count);
    }

    [Theory]
    [InlineData("/ru/author-u1/novels?sort=cycles&scroll-to=Alpha")]
    [InlineData("/ru/other-u2/novels?sort=cycles&scroll-to=Alpha&page=2")]
    [InlineData("/ru/author-u1/novels?sort=cycles&scroll-to=Other&page=2")]
    [InlineData("https://outside.invalid/ru/author-u1/novels?sort=cycles&scroll-to=Alpha&page=2")]
    public async Task RepeatedOrForeignPaginationFailsWithoutFollowingIt(string next)
    {
        using var fixture = new Fixture("litnet.com", _ => Html(LegacyGroup("Alpha", 2, ("/ru/book/one-b1", "Первая", "1")) +
            $"<a rel='next' href='{WebUtility.HtmlEncode(next)}'>Далее</a>"));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Getter.GetSeriesAsync(new Uri("https://litnet.com/ru/author-u1/novels?sort=cycles&scroll-to=Alpha")));
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task SelectedCycleMustExistAndDoesNotFallBackToAnotherCycle()
    {
        using var fixture = new Fixture("booknet.ua", _ => Html(ModernGroup("1", "Другой", 1, "книга", ("/book/one-b1", "Первая", "1"))));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Getter.GetSeriesAsync(new Uri("https://booknet.ua/author-u1/cycles?cycle_id=2")));
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task DuplicateBookIdentityDoesNotSatisfyExpectedCount()
    {
        using var fixture = new Fixture("booknet.ua", _ => Html(ModernGroup("1", "Цикл", 2, "книги",
            ("/book/one-b1", "Первая", "1"), ("/book/renamed-b1", "Та же книга", "2"))));
        var result = await fixture.Getter.GetSeriesAsync(new Uri("https://booknet.ua/author-u1/cycles?cycle_id=1"));
        Assert.Single(result.Books);
        Assert.False(result.IsComplete);
    }

    [Fact]
    public async Task UnsupportedEditionTypeIsExplicitInsteadOfSilentlyMissing()
    {
        using var fixture = new Fixture("booknet.ua", _ => Html(ModernGroup("1", "Цикл", 1, "книга", ("/unknown/1", "Особое издание", "1"))));
        var result = await fixture.Getter.GetSeriesAsync(new Uri("https://booknet.ua/author-u1/cycles?cycle_id=1"));
        Assert.True(result.IsComplete);
        Assert.NotEmpty(Assert.Single(result.Books).UnsupportedReason);
    }

    [Theory]
    [InlineData("<h1>Проверка браузера</h1>")]
    [InlineData("<div class='bn_author__cycles-item' id='cycle-1'><div class='bn_author__cycles-item-title'>Цикл</div></div>")]
    public async Task UnknownMarkupCannotProduceEmptyCompleteSeries(string html)
    {
        using var fixture = new Fixture("booknet.ua", _ => Html(html));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Getter.GetSeriesAsync(new Uri("https://booknet.ua/author-u1/cycles?cycle_id=1")));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(404)]
    public async Task HttpFailureIsPreservedWithoutAuthorizationOrApiFallback(int status)
    {
        using var fixture = new Fixture("litnet.com", _ => new HttpResponseMessage((HttpStatusCode)status));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Getter.FindSeriesAsync(new Uri("https://litnet.com/ru/book/title-b1")));
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task CancellationIsObservedBeforeAnyRequest()
    {
        using var fixture = new Fixture("litnet.com", _ => throw new InvalidOperationException());
        fixture.Config.CancellationToken = new CancellationToken(canceled: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Getter.FindSeriesAsync(new Uri("https://litnet.com/ru/book/title-b1")));
        Assert.Empty(fixture.Requests);
    }

    private static string LegacyGroup(string title, int count, params (string Url, string Title, string Number)[] books)
        => $"<table class='table'><tr><td><div><h3 class='pull-left'>{WebUtility.HtmlEncode(title)} ({count} книги)</h3></div><table><tbody>" +
           string.Concat(books.Select(book => $"<div class='book-item'><span class='priority_cycle'>{book.Number}</span><h4 class='book-title'><a href='{WebUtility.HtmlEncode(book.Url)}'>{book.Title}</a></h4><p class='author-wr'><a class='author'>Автор</a></p></div>")) +
           "</tbody></table></td></tr></table>";

    private static string AngularCard(string id, string bookUrl, string cycleTitle, string cycleUrl)
    {
        var state = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["book-page-main"] = new { data = new { card = new { id, link = bookUrl, cycle = new { name = cycleTitle, link = cycleUrl } } } },
            ["get-book-page-widgets-640815"] = new { card = new { id = "999", cycle = new { name = "Recommendation", link = "https://litnet.com/ru/other-u3/novels?sort=cycles&scroll-to=Recommendation" } } }
        }).Replace("/", "\\u002F", StringComparison.Ordinal);
        return "<div class='view-book-page-header-desktop'><p class='view-book-page-header-desktop__cycle ng-star-inserted' jsaction='click:;'>" +
               $"В цикле: <span>{WebUtility.HtmlEncode(cycleTitle)}</span></p></div><script id='ng-state' type='application/json'>{state}</script>";
    }

    private static string ModernGroup(string id, string title, int count, string countLabel, params (string Url, string Title, string Number)[] books)
        => $"<div class='bn_author__cycles-item' id='cycle-{id}'><div class='bn_author__cycles-item-title'>{WebUtility.HtmlEncode(title)}</div><div class='bn_author__cycles-item-counter'>{count} {countLabel}</div><div class='bn_author__cycles-item-content'>" +
           string.Concat(books.Select(book => $"<div class='bn_book-row__vert-item'><span class='bn_book-row__vert-item-counter'>{book.Number}</span><div class='bn_book-row__vert-item-title'><a href='{WebUtility.HtmlEncode(book.Url)}'>{book.Title}</a></div></div>")) + "</div></div>";

    private static HttpResponseMessage Html(string html) => new(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

    private sealed class Fixture : IDisposable
    {
        public readonly List<Uri> Requests = [];
        public BookGetterConfig Config { get; }
        public LitnetGetterBase Getter { get; }

        public Fixture(string host, Func<Uri, HttpResponseMessage> respond)
        {
            Config = AfAuditSupport.Config(new AfAuditSupport.Handler(request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(host, request.RequestUri!.Host);
                Assert.Equal("https", request.RequestUri.Scheme);
                Assert.DoesNotContain("/read", request.RequestUri.AbsolutePath);
                Assert.DoesNotContain("user_token", request.RequestUri.Query);
                Assert.Null(request.Headers.Authorization);
                Assert.False(request.Headers.Contains("Cookie"));
                Requests.Add(request.RequestUri);
                return respond(request.RequestUri);
            }));
            Getter = host switch
            {
                "booknet.com" => new BooknetComGetter(Config), "booknet.ua" => new BooknetUaGetter(Config), _ => new LitnetGetter(Config)
            };
        }

        public void Dispose() => Getter.Dispose();
    }
}
