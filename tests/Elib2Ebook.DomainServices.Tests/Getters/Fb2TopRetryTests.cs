using System.Net;
using System.Net.Http.Headers;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.Fb2Top.Getters;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public class Fb2TopRetryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Temporary503InSecondChapterRetriesWithoutDroppingOrRepeatingFirst(bool ladyLib)
    {
        var chapters = new List<string>();
        var secondAttempts = 0;
        using var config = AfAuditSupport.Config(new AfAuditSupport.Handler(request =>
        {
            var path = request.RequestUri!.PathAndQuery;
            if (path == "/example") return Html(Card);
            chapters.Add(path);
            if (path == "/second" && ++secondAttempts == 1)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero) }
                };
            return Html("<section><p>" + (path == "/first" ? "Текст первой" : "Текст второй") + "</p></section>");
        }), new Options { NoImage = true });
        using Fb2TopGetterBase getter = ladyLib ? new LadyLibGetter(config) : new Fb2TopGetter(config);
        using var book = await getter.Get(new Uri(ladyLib ? "https://ladylib.top/example" : "https://fb2.top/example"));
        Assert.Equal(["/first", "/second", "/second"], chapters);
        Assert.Equal(["Первая", "Вторая"], book.Chapters.Select(chapter => chapter.Title));
        Assert.Contains("Текст первой", book.Chapters.First().Content);
        Assert.Contains("Текст второй", book.Chapters.Last().Content);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, 0, 1)]
    [InlineData(HttpStatusCode.TooManyRequests, 0, 1)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 60, 1)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 0, 5)]
    public async Task RefusalIsNotPartialSuccessAndRetryCountIsBounded(HttpStatusCode status, int retrySeconds, int expectedAttempts)
    {
        var attempts = 0;
        using var config = AfAuditSupport.Config(new AfAuditSupport.Handler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/example") return Html(Card);
            if (request.RequestUri.AbsolutePath == "/first") return Html("<section><p>Первая глава доступна.</p></section>");
            attempts++;
            var response = new HttpResponseMessage(status);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(retrySeconds));
            return response;
        }), new Options { NoImage = true });
        using var getter = new Fb2TopGetter(config);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => getter.Get(new Uri("https://fb2.top/example")));
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(expectedAttempts, attempts);
    }

    private const string Card = """
        <h1 class="book-title">Тестовая книга</h1>
        <div class="card-body"><ul><li><a href="/first">Первая</a></li><li><a href="/second">Вторая</a></li></ul></div>
        """;
    private static HttpResponseMessage Html(string html) => new(HttpStatusCode.OK) { Content = new StringContent(html) };
}
