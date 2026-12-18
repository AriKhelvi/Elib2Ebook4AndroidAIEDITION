using System.Net;
using System.Text.Json;
using E2E.Droid.Services;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Misc;
using Elib2Ebook.ExternalServices.RoyalRoad;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public class RoyalRoadGetterTests
{
    private const string Card = "https://www.royalroad.com/fiction/190085/save-the-heroine";

    private static string PaginatedCard(int total = 39)
    {
        var chapters = Enumerable.Range(1, total).Select(i => new
        {
            id = 100 - i,
            title = i == 21 ? "Глава 21 ]; \"текст\"" : $"Глава {i}",
            order = i - 1,
            url = $"/fiction/190085/save-the-heroine/chapter/{100 - i}/part-{i}",
            isUnlocked = true
        }).ToList();
        var rows = chapters.Take(20).Select(c => $"""
            <tr class="chapter-row"><td><a href="https://www.royalroad.com{c.url}">{c.title}</a></td>
            <td><a href="{c.url}">Вчера</a></td></tr>
            """);
        var data = JsonSerializer.Serialize(chapters.AsEnumerable().Reverse().Append(chapters[0]));
        return $$"""
            <h1>Книга</h1><span class="label label-default">{{total}} Chapters</span>
            <table id="chapters">{{string.Concat(rows)}}</table>
            <script>
                window.chapters = {{data}};
                window.volumes = [];
            </script>
            """;
    }

    [Fact]
    public void ParsesAllPagesInReadingOrderOncePerChapter()
    {
        var toc = RoyalRoadGetter.ParseTableOfContents(PaginatedCard(), new Uri(Card + "?ref=test#toc"));
        Assert.Equal(Enumerable.Range(1, 39).Select(i => $"{Card}/chapter/{100 - i}/part-{i}"),
            toc.Select(c => c.Url.AbsoluteUri));
        Assert.Equal("Глава 21 ]; \"текст\"", toc[20].Title);
    }

    [Fact]
    public void ParsesStandaloneArrayBeforeTheTableIsRendered()
    {
        const string html = """
            <span class="label">1 Chapter</span>
            <script>window.chapters = [{"title":"Глава","url":"/fiction/190085/chapter/3"}];</script>
            """;
        var chapter = Assert.Single(RoyalRoadGetter.ParseTableOfContents(html, new Uri(Card)));
        Assert.Equal("Глава", chapter.Title);
        Assert.Equal("https://www.royalroad.com/fiction/190085/chapter/3", chapter.Url.AbsoluteUri);
    }

    [Fact]
    public async Task RangeCanStartBeyondVisibleTable()
    {
        var requests = new List<string>();
        var handler = new AfAuditSupport.Handler(request =>
        {
            requests.Add(request.RequestUri.AbsoluteUri);
            return Html(request.RequestUri.AbsoluteUri == Card
                ? PaginatedCard()
                : "<div class='chapter-content'><p>Текст</p></div>");
        });
        using var getter = new RoyalRoadGetter(AfAuditSupport.Config(handler, new Options { Start = 21, End = 22 }));
        using var book = await getter.Get(new Uri(Card));
        Assert.Equal(new[] { Card, Card + "/chapter/79/part-21", Card + "/chapter/78/part-22" }, requests);
        Assert.Equal(new[] { "Глава 21 ]; \"текст\"", "Глава 22" }, book.Chapters.Select(c => c.Title));
    }

    [Fact]
    public void LegacyRowsAcceptAbsoluteLinksAndDeduplicateByChapterId()
    {
        var html = $"""
            <span class="label">2 Chapters</span>
            <table>
                <tr class="chapter-row"><td><a href="{Card}/chapter/3/first?ref=user#text">A &amp; B</a></td></tr>
                <tr class="chapter-row"><td><a href="/fiction/190085/chapter/3">Повтор</a></td></tr>
                <tr class="chapter-row"><td><a href="/fiction/190085/chapter/1">A &amp; B</a></td></tr>
            </table>
            """;
        var toc = RoyalRoadGetter.ParseTableOfContents(html, new Uri(Card));
        Assert.Equal(new[] { Card + "/chapter/3/first", "https://www.royalroad.com/fiction/190085/chapter/1" },
            toc.Select(c => c.Url.AbsoluteUri));
        Assert.All(toc, c => Assert.Equal("A & B", c.Title));
    }

    [Fact]
    public async Task IncompleteTableFailsBeforeApplyingSelectedRange()
    {
        var handler = new AfAuditSupport.Handler(_ => Html(PaginatedCard(20).Replace("20 Chapters", "39 Chapters")));
        using var getter = new RoyalRoadGetter(AfAuditSupport.Config(handler, new Options { End = 1 }));
        var error = await Assert.ThrowsAsync<IncompleteBookException>(() => getter.Get(new Uri(Card)));
        Assert.Contains("20 глав из 39", error.Message);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("<span class='label'>2 Chapters</span>")]
    [InlineData("<div class='table-footer'><ul class='pagination-small'><li>1</li><li>2</li></ul></div>")]
    [InlineData("<script>window.chapters = [{</script>")]
    [InlineData("<script>window.chapters = [{\"title\":\"Глава 2\",\"url\":\"/fiction/190085/chapter/2\"}];</script>")]
    [InlineData("<script>window.chapters = [{\"order\":0,\"title\":\"A\",\"url\":\"/fiction/190085/chapter/1\"},{\"order\":2,\"title\":\"C\",\"url\":\"/fiction/190085/chapter/3\"}];</script>")]
    [InlineData("<script>window.chapters = [{\"id\":7,\"title\":\"Глава\",\"url\":\"/fiction/190085/chapter/1\"}];</script>")]
    [InlineData("<script>window.chapters = [{\"title\":\"Глава\",\"isUnlocked\":false,\"url\":\"/fiction/190085/chapter/1\"}];</script>")]
    public void MissingChaptersCannotSilentlyFallBackToFirstPage(string additional)
    {
        const string row = "<table><tr class='chapter-row'><td><a href='/fiction/190085/chapter/1'>Глава</a></td></tr></table>";
        Assert.Throws<IncompleteBookException>(() => RoyalRoadGetter.ParseTableOfContents(row + additional, new Uri(Card)));
    }

    [Theory]
    [InlineData("https://royalroad.com.example.org/fiction/190085/chapter/1")]
    [InlineData("//example.org/fiction/190085/chapter/1")]
    [InlineData("https://user@royalroad.com/fiction/190085/chapter/1")]
    [InlineData("https://royalroad.com:8443/fiction/190085/chapter/1")]
    [InlineData("http://royalroad.com/fiction/190085/chapter/1")]
    [InlineData("/fiction/42/chapter/1")]
    [InlineData("/fiction/190085/chapter/bad")]
    [InlineData("javascript:void(0)")]
    [InlineData("")]
    public void BothMarkupVariantsRejectInvalidChapterLinks(string href)
    {
        var row = $"<table><tr class='chapter-row'><td><a href='{href}'>Глава</a></td></tr></table>";
        var script = $$"""<script>window.chapters = [{"title":"Глава","url":"{{href}}"}];</script>""";
        Assert.Throws<IncompleteBookException>(() => RoyalRoadGetter.ParseTableOfContents(row, new Uri(Card)));
        Assert.Throws<IncompleteBookException>(() => RoyalRoadGetter.ParseTableOfContents(script, new Uri(Card)));
    }

    [Theory]
    [InlineData("<h1>Войдите на сайт</h1>")]
    [InlineData("<div class='chapter-content'><p> </p></div>")]
    public async Task MissingChapterBodyDoesNotCreateAnEmptyBook(string response)
    {
        var handler = new AfAuditSupport.Handler(request =>
            Html(request.RequestUri.AbsoluteUri == Card ? PaginatedCard() : response));
        using var getter = new RoyalRoadGetter(AfAuditSupport.Config(handler, new Options { End = 1 }));
        await Assert.ThrowsAsync<IncompleteBookException>(() => getter.Get(new Uri(Card)));
        Assert.Equal(2, handler.Calls);
    }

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
