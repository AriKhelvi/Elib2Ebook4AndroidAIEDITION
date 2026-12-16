using System.Net;
using System.Web;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.Litnet.Getters;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public class BooknetWebSessionTests
{
    [Theory]
    [InlineData("booknet.com")]
    [InlineData("booknet.ua")]
    public async Task BrowserReaderUsesAllPagesAndNeverLegacyApi(string host)
    {
        var requests = new List<string>();
        using var config = BrowserSessionAdapterTests.Create(host, request =>
        {
            Assert.Equal(host, request.RequestUri!.Host);
            Assert.Contains("session=fake", request.Headers.GetValues("Cookie").Single());
            requests.Add(request.RequestUri.AbsolutePath);
            if (request.RequestUri.AbsolutePath.Contains("/book/")) return Html(Card());
            if (request.Method == HttpMethod.Get) return Html(Reader());
            var form = HttpUtility.ParseQueryString(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.Equal("42", form["chapterId"]);
            Assert.Equal("csrf-test", form["_csrf"]);
            Assert.Equal("XMLHttpRequest", request.Headers.GetValues("X-Requested-With").Single());
            var page = int.Parse(form["page"]!);
            Assert.Equal(page == 1 ? "" : "reader-test", form["rsid"]);
            return Page(page);
        });
        using LitnetGetterBase getter = host == "booknet.com" ? new BooknetComGetter(config) : new BooknetUaGetter(config);
        await getter.Init();
        await getter.AuthorizeBrowserSession();
        using var book = await getter.Get(new Uri($"https://{host}/book/book-b123"));
        var content = Assert.Single(book.Chapters).Content;
        Assert.Contains("Страница 1", content);
        Assert.Contains("Страница 2", content);
        Assert.DoesNotContain("Только начало из HTML", content);
        Assert.Equal(4, requests.Count);
    }

    [Fact]
    public async Task RangeSelectsChapterBeforeReaderRequests()
    {
        var ids = new List<string>();
        using var config = BrowserSessionAdapterTests.Create("booknet.com", request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/book/")) return Html(Card(second: true));
            if (request.Method == HttpMethod.Get)
            {
                ids.Add(HttpUtility.ParseQueryString(request.RequestUri.Query)["c"]!);
                return Html(Reader("43"));
            }
            return Page(1, total: 1);
        }, options: new Options { Start = 2, End = 2 });
        using var getter = new BooknetComGetter(config);
        await getter.AuthorizeBrowserSession();
        using var book = await getter.Get(new Uri("https://booknet.com/book/book-b123"));
        Assert.Equal("43", Assert.Single(ids));
        Assert.Equal("Глава 2", Assert.Single(book.Chapters).Title);
    }

    [Theory]
    [InlineData(0, 123, 1, 2, false)]
    [InlineData(1, 999, 1, 2, false)]
    [InlineData(1, 123, 2, 2, true)]
    [InlineData(1, 123, 1, 2, true)]
    [InlineData(1, 123, 1, 10001, false)]
    public async Task DenialAndInconsistentPagesNeverBecomePartialSuccess(int status, int idBook, int page, int totalPages, bool last)
    {
        using var config = BrowserSessionAdapterTests.Create("booknet.com", request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/book/")) return Html(Card());
            if (request.Method == HttpMethod.Get) return Html(Reader());
            return AfAuditSupport.Json(new { status, idBook, page, totalPages, isLastPage = last, data = "<p>Неполный текст</p>" });
        });
        using var getter = new BooknetComGetter(config);
        await getter.AuthorizeBrowserSession();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri("https://booknet.com/book/book-b123")));
        Assert.Contains("Неполная книга не будет сохранена", error.Message);
    }

    [Fact]
    public async Task HttpForbiddenIsNotRetriedOrReplacedWithGuestSession()
    {
        var calls = 0;
        using var config = BrowserSessionAdapterTests.Create("booknet.com", request =>
        {
            calls++;
            if (request.RequestUri!.AbsolutePath.Contains("/book/")) return Html(Card());
            if (request.Method == HttpMethod.Get) return Html(Reader());
            return new(HttpStatusCode.Forbidden) { Content = new StringContent("denied") };
        });
        using var getter = new BooknetComGetter(config);
        await getter.AuthorizeBrowserSession();
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => getter.Get(new Uri("https://booknet.com/book/book-b123")));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task ForeignChapterLinkIsRejectedWithoutForwardingSession()
    {
        var calls = 0;
        using var config = BrowserSessionAdapterTests.Create("booknet.com", _ => { calls++; return Html(Card().Replace("/reader/book-b123?c=42", "https://foreign.example/reader/book-b123?c=42")); });
        using var getter = new BooknetComGetter(config);
        await getter.AuthorizeBrowserSession();
        await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri("https://booknet.com/book/book-b123")));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("123", "/writer-u17/cycles?cycle_id=5", true)]
    [InlineData("124", "/writer-u17/cycles?cycle_id=5", false)]
    [InlineData("123", "https://foreign.example/writer-u17/cycles?cycle_id=5", false)]
    [InlineData("123", "/writer-u17/cycles?cycle_id=invalid", false)]
    public async Task ReadsSeriesOfCurrentBookOnlyFromExistingCard(string id, string link, bool hasSeries)
    {
        var calls = 0;
        var card = Card() + $"""
            <div class="bn_book__cycles">
                <div class="bn_book__cycles-item current">
                    <a class="bn_book__cycles-item-link" href="/book/book-b{id}"></a>
                    <div class="bn_book__cycles-item-number">№ 2</div>
                </div>
                <div class="bn_book__cycles-more">
                    <a href="{link}">Серія (3 книги)</a>
                    <div class="bn_book__cycles-more-description">“Солнце &amp; Луна”</div>
                </div>
            </div>
            """;
        using var config = BrowserSessionAdapterTests.Create("booknet.ua", _ => { calls++; return Html(card); },
            options: new Options { NoChapters = true });
        using var getter = new BooknetUaGetter(config);
        await getter.AuthorizeBrowserSession();
        using var book = await getter.Get(new Uri("https://booknet.ua/book/book-b123"));
        Assert.Equal(1, calls);
        if (!hasSeries) { Assert.Null(book.Seria); return; }
        Assert.Equal("Солнце & Луна", book.Seria.Name);
        Assert.Equal("2", book.Seria.Number);
        Assert.Equal("https://booknet.ua/writer-u17/cycles?cycle_id=5", book.Seria.Url.AbsoluteUri);
    }

    [Fact]
    public async Task PreviewDoesNotFetchChapterOrLegacyApi()
    {
        var calls = 0;
        using var config = BrowserSessionAdapterTests.Create("booknet.com", _ => { calls++; return Html(Card()); }, options: new Options { NoChapters = true });
        using var getter = new BooknetComGetter(config);
        await getter.AuthorizeBrowserSession();
        using var book = await getter.GetPreview(new Uri("https://booknet.com/book/book-b123"));
        Assert.Equal("Книга", book.Title);
        Assert.Empty(book.Chapters);
        Assert.Equal(1, calls);
    }

    private static HttpResponseMessage Html(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    private static HttpResponseMessage Page(int page, int total = 2) => AfAuditSupport.Json(new
    { status = 1, idBook = 123, page, totalPages = total, isLastPage = page == total, data = $"<p>Страница {page}</p>", readSessionId = "reader-test" });
    private static string Card(bool second = false) => "<h1 class='bn_book__header-title'>Книга</h1><h2 class='bn_book__header-author-item-name'><a href='/author-u3'>Автор</a></h2>" +
        Row(42, "Глава 1") + (second ? Row(43, "Глава 2") : "");
    private static string Row(int id, string title) => $"<div class='bn_book__chapters-item'><a class='bn_book__chapters-item-link' href='/reader/book-b123?c={id}'></a><span class='bn_book__chapters-item-title'>{title}</span></div>";
    private static string Reader(string id = "42") => $"<meta name='csrf-token' content='csrf-test'><div class='reader-text' data-chapter='{id}' data-b='123'><p>Только начало из HTML</p></div>";
}
