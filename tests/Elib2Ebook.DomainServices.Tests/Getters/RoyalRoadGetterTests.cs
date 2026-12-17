using System.Net;
using E2E.Droid.Services;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Misc;
using Elib2Ebook.ExternalServices.RoyalRoad;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public class RoyalRoadGetterTests
{
    private const string Card = "https://www.royalroad.com/fiction/190085/save-the-heroine";

    [Fact]
    public async Task FullAddressIsUsedOnceForPreviewAndDownload()
    {
        var requests = new List<string>();
        var handler = new AfAuditSupport.Handler(request =>
        {
            requests.Add(request.RequestUri.AbsoluteUri);
            return Html(request.RequestUri.AbsolutePath.Contains("/chapter/")
                ? "<div class='chapter-content'><p>Текст первой главы.</p></div>"
                : """
                  <h1>Книга</h1>
                  <div class="fic-header"><h4><a href="/profile/42">Автор</a></h4></div>
                  <table>
                    <tr class="chapter-row"><td><a href="/fiction/190085/save-the-heroine/chapter/1/one">Глава 1</a></td></tr>
                    <tr class="chapter-row"><td><a href="/fiction/190085/save-the-heroine/chapter/2/two">Глава 2</a></td></tr>
                  </table>
                  """);
        });
        var config = AfAuditSupport.Config(handler, new Options { End = 1, BookNamePattern = "{Book.Title}" });
        using var getter = new RoyalRoadGetter(config);
        var previews = 0;
        getter.OnPreview = preview =>
        {
            previews++;
            Assert.Single(requests);
            Assert.Equal("Книга", preview.Title);
            Assert.Equal(Card, preview.Url.AbsoluteUri);
        };

        using var book = await getter.Get(new Uri(Card + "?ref=test#toc"));

        Assert.Equal(1, previews);
        Assert.Equal(new[] { Card + "?ref=test", Card + "/chapter/1/one" }, requests);
        Assert.Equal("https://www.royalroad.com/profile/42", book.Author.Url.AbsoluteUri);
        Assert.Contains("Текст первой главы.", Assert.Single(book.Chapters).Content);

        config.Options.SavePath = config.TempFolder.Path;
        try
        {
            foreach (var format in new[] { "epub", "fb2" })
            {
                await BuilderProvider.Get(format, config.Options, config.Logger).Build(book);
                var path = Assert.Single(Directory.GetFiles(config.Options.SavePath, "*." + format));
                var checks = DiagnosticBookChecks.CheckFile(path, expectedChapters: 1);
                Assert.NotEmpty(checks);
                Assert.All(checks, check => Assert.True(check.Passed || check.Warning, check.Message));
            }
        }
        finally
        {
            config.TempFolder.DeleteForce();
        }
    }

    [Theory]
    [InlineData(Card, Card)]
    [InlineData(Card + "/", Card + "/")]
    [InlineData("http://royalroad.com/fiction/42/name", "https://royalroad.com/fiction/42/name")]
    [InlineData("https://royalroad.com/fiction/42", "https://royalroad.com/fiction/42")]
    [InlineData(Card + "/chapter/12/twelve?comment=1", Card)]
    [InlineData("https://royalroad.com/fiction/42/chapter/chapter/12/twelve", "https://royalroad.com/fiction/42/chapter")]
    [InlineData("https://www.royalroad.com/fiction/42/chapter/12/twelve", "https://www.royalroad.com/fiction/42")]
    public async Task BookAndChapterLinksResolveToTheBook(string input, string expected)
    {
        Uri requested = null;
        var handler = new AfAuditSupport.Handler(request =>
        {
            requested = request.RequestUri;
            return Html("<h1>Книга</h1>");
        });
        using var getter = new RoyalRoadGetter(AfAuditSupport.Config(handler, new Options { NoChapters = true }));
        using var book = await getter.Get(new Uri(input));
        Assert.Equal(expected, requested.AbsoluteUri);
        Assert.Equal(expected, book.Url.AbsoluteUri);
        Assert.Empty(book.Chapters);
    }

    [Fact]
    public async Task ForbiddenDoesNotRetryWithShortAddress()
    {
        var handler = new AfAuditSupport.Handler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        using var getter = new RoyalRoadGetter(AfAuditSupport.Config(handler));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => getter.Get(new Uri(Card)));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("https://royalroad.com.example.org/fiction/42/name")]
    [InlineData("https://royalroad.com:8443/fiction/42/name")]
    [InlineData("https://user@royalroad.com/fiction/42/name")]
    [InlineData("https://royalroad.com/fiction/chapter/42")]
    public async Task InvalidAddressFailsBeforeRequest(string input)
    {
        var handler = new AfAuditSupport.Handler(_ => Html(""));
        using var getter = new RoyalRoadGetter(AfAuditSupport.Config(handler));
        await Assert.ThrowsAsync<ArgumentException>(() => getter.Get(new Uri(input)));
        Assert.Equal(0, handler.Calls);
    }

    private static HttpResponseMessage Html(string content)
        => new(HttpStatusCode.OK) { Content = new StringContent(content) };
}
