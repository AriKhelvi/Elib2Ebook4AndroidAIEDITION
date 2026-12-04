using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Elib2Ebook.DomainServices.Builders;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.Topotoon;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class TopotoonGetterTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "topotoon-test-" + Guid.NewGuid().ToString("N"));
    private const string BookUrl = "https://www.topotoon.ru/comics/test-story-123/";
    // Обезличенная структура публичной карточки 142533 и /public/comic/142533/episode/1/, 05.12.2026.
    private const string CardJson = """
        {"props":{"pageProps":{"data":{"work":{"comic":{"data":{
        "id":123,"workTitle":"Комикс","description":"Описание","author":{"nick":"Автор"},"contributors":[],
        "source":"local","subscription":null,"isProtected":false,"episodesCount":2,
        "episodes":[{"id":501,"episodeNum":1,"title":"Первая"},{"id":502,"episodeNum":2,"title":"Вторая"}]
        }}}}}}}
        """;
    private const string First = """
        {"id":501,"episodeNum":1,"workInfo":{"id":123},"imageStorage":"list","content":{
        "desktop":[{"url":"https://prod-images.topotoon.ru/one.png"},{"url":"https://prod-images.topotoon.ru/two.png"}],
        "mobile":[{"url":"https://prod-images.topotoon.ru/mobile.png"}]}}
        """;
    private const string Second = """
        {"id":502,"episodeNum":2,"workInfo":{"id":123},"imageStorage":"list","content":{
        "desktop":[{"url":"https://prod-images.topotoon.ru/three.png"}]}}
        """;

    [Fact]
    public async Task FinishedCbzIncludesAllPagesInOrderEvenWithTextIllustrationsDisabled()
    {
        var requests = new List<string>();
        var options = new Options { NoImage = true, Format = ["cbz"], SavePath = _directory, BookNamePattern = "{Book.Title}" };
        using var config = AfAuditSupport.Config(Handler(requests), options);
        using var getter = new TopotoonGetter(config);
        using var book = await getter.Get(new Uri(BookUrl));
        Assert.Equal("Комикс", book.Title);
        Assert.Equal("Автор", book.Author.Name);
        Assert.Equal(2, book.Chapters.Count());
        Assert.Equal(new[] { 2, 1 }, book.Chapters.Select(chapter => chapter.Images.Count()));
        await new CbzBuilder(options, NullLogger.Instance).Build(book);
        using var archive = ZipFile.OpenRead(Assert.Single(Directory.GetFiles(_directory, "*.cbz")));
        var images = archive.Entries.Where(entry => entry.Name.EndsWith(".png")).ToList();
        Assert.Equal(3, images.Count);
        Assert.Equal(new[] { "/one.png", "/two.png", "/three.png" }, requests.Where(path => path.EndsWith(".png")));
        Assert.DoesNotContain(requests, path => path.Contains("/episode/501/"));
        Assert.Equal(6, requests.Count); // Одна карточка, два списка страниц, три изображения.
    }

    [Fact]
    public async Task PreviewAndReaderUrlReuseCardAndRangeRequestsOnlySelectedEpisode()
    {
        var requests = new List<string>();
        var options = new Options { NoChapters = true, Start = 2, End = 2 };
        using var config = AfAuditSupport.Config(Handler(requests), options);
        using var getter = new TopotoonGetter(config);
        using var preview = await getter.Get(new Uri(BookUrl + "episode/2/"));
        Assert.Empty(preview.Chapters);
        Assert.Single(requests);
        options.NoChapters = false;
        using var book = await getter.Get(new Uri(BookUrl));
        Assert.Equal("Вторая", Assert.Single(book.Chapters).Title);
        Assert.Equal(new[] { "/comics/test-story-123/", "/api/cre8/public/comic/123/episode/2/", "/three.png" }, requests);
    }

    [Theory]
    [InlineData("\"subscription\":null", "\"subscription\":\"paid_content\"")]
    [InlineData("\"isProtected\":false", "\"isProtected\":true")]
    public async Task PaidOrProtectedBooksFailBeforeEpisodeOrImageRequests(string oldValue, string newValue)
    {
        var requests = new List<string>();
        using var config = AfAuditSupport.Config(Handler(requests, CardJson.Replace(oldValue, newValue)), new Options());
        using var getter = new TopotoonGetter(config);
        var error = await Assert.ThrowsAsync<NotSupportedException>(() => getter.Get(new Uri(BookUrl)));
        Assert.Contains("официальное приложение Topotoon", error.Message);
        Assert.Single(requests);
    }

    [Theory]
    [InlineData("\"episodesCount\":2", "\"episodesCount\":3")]
    [InlineData("\"episodeNum\":2", "\"episodeNum\":1")]
    [InlineData("\"id\":502", "\"id\":501")]
    [InlineData("\"id\":123", "\"id\":999")]
    public async Task IncompleteOrAmbiguousTocDoesNotProducePartialComic(string oldValue, string newValue)
    {
        var requests = new List<string>();
        using var config = AfAuditSupport.Config(Handler(requests, CardJson.Replace(oldValue, newValue)), new Options());
        using var getter = new TopotoonGetter(config);
        await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri(BookUrl)));
        Assert.Single(requests);
    }

    [Theory]
    [InlineData("{\"id\":501,\"episodeNum\":1,\"workInfo\":{\"id\":999},\"imageStorage\":\"list\"}")]
    [InlineData("{\"id\":501,\"episodeNum\":1,\"workInfo\":{\"id\":123},\"imageStorage\":\"encrypted\"}")]
    [InlineData("{\"id\":501,\"episodeNum\":1,\"workInfo\":{\"id\":123},\"imageStorage\":\"list\",\"content\":{\"desktop\":[]}}")]
    [InlineData("{\"id\":501,\"episodeNum\":1,\"workInfo\":{\"id\":123},\"imageStorage\":\"list\",\"content\":{\"desktop\":[{\"url\":\"http://example.org/a.jpg\"}]}}")]
    [InlineData("{\"id\":501,\"episodeNum\":1,\"workInfo\":{\"id\":123},\"imageStorage\":\"list\",\"content\":{\"desktop\":[{\"url\":\"https://example.org/a.jpg\"},{\"url\":\"https://example.org/a.jpg\"}]}}")]
    public async Task WrongProtectedOrEmptyEpisodeCannotBeReportedAsSuccess(string first)
    {
        var requests = new List<string>();
        using var config = AfAuditSupport.Config(Handler(requests, first: first), new Options());
        using var getter = new TopotoonGetter(config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri(BookUrl)));
        Assert.Contains("Неполный комикс", error.Message);
        Assert.Equal(2, requests.Count);
    }

    [Fact]
    public async Task MissingRequiredPageStopsWithoutSkippingToNextEpisode()
    {
        var requests = new List<string>();
        using var config = AfAuditSupport.Config(Handler(requests, brokenImage: true), new Options { NoImage = true });
        using var getter = new TopotoonGetter(config);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => getter.Get(new Uri(BookUrl)));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.Equal(4, requests.Count);
        Assert.DoesNotContain(requests, request => request.EndsWith("/episode/2/"));
    }

    [Fact]
    public async Task SelectedChapterValidationRunsBeforeRequestingAnyPages()
    {
        var requests = new List<string>();
        var episodes = Enumerable.Range(1, 1251).Select(n => new { id = n + 1000, episodeNum = n, title = "Выпуск " + n });
        var payload = JsonSerializer.Serialize(new { props = new { pageProps = new { data = new { work = new { comic = new { data = new {
            id = 123, workTitle = "Комикс", author = new { nick = "Автор" }, episodesCount = 1251, episodes
        } } } } } } });
        var options = new Options();
        using var config = AfAuditSupport.Config(Handler(requests, payload), options);
        config.ValidateSelectedChapterCount = count => { if (count > 1250) throw new InvalidOperationException("Лимит 1250"); };
        using var getter = new TopotoonGetter(config);
        await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri(BookUrl)));
        Assert.Single(requests);
        options.Start = 1251;
        options.End = 1251;
        var checkedCount = 0;
        config.ValidateSelectedChapterCount = count => { checkedCount = count; throw new InvalidOperationException("stop"); };
        await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri(BookUrl)));
        Assert.Equal(1, checkedCount);
        Assert.Single(requests);
    }

    private static AfAuditSupport.Handler Handler(List<string> requests, string card = CardJson, string first = First, bool brokenImage = false)
        => new(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Add(path);
            if (path == "/comics/test-story-123/") return Text("<script id='__NEXT_DATA__' type='application/json'>" + card + "</script>", "text/html");
            if (path.StartsWith("/api/cre8/"))
            {
                Assert.Equal("backend.topotoon.ru", request.RequestUri.Host);
                Assert.Equal(BookUrl, request.Headers.Referrer?.AbsoluteUri);
                Assert.Equal("https://www.topotoon.ru", Assert.Single(request.Headers.GetValues("Origin")));
                return path switch
                {
                    "/api/cre8/public/comic/123/episode/1/" => Text(first, "application/json"),
                    "/api/cre8/public/comic/123/episode/2/" => Text(Second, "application/json"),
                    _ => throw new InvalidOperationException("Неожиданный API-запрос: " + path)
                };
            }
            if (path is "/one.png" or "/two.png" or "/three.png")
            {
                Assert.Equal(BookUrl, request.Headers.Referrer?.AbsoluteUri);
                if (brokenImage && path == "/two.png") return new HttpResponseMessage(HttpStatusCode.Forbidden);
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jWl8AAAAASUVORK5CYII="))
                };
                response.Content.Headers.ContentType = new("image/png");
                return response;
            }
            throw new InvalidOperationException("Неожиданный запрос: " + path);
        });
    private static HttpResponseMessage Text(string content, string type)
        => new(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, type) };
    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
}
