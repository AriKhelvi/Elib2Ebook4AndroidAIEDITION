using System.Net;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.Boosty;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public class BoostyPostTests
{
    private const string Id = "635b31db-e045-48c3-a9ae-105b27f6072c";
    private static readonly Uri Url = new($"https://boosty.to/test/posts/{Id}");

    [Fact]
    public async Task PostLinkFetchesOnlySelectedPostAndPreservesLinksInsteadOfFollowingThem()
    {
        var urls = new List<Uri>();
        var handler = new AfAuditSupport.Handler(request =>
        {
            urls.Add(request.RequestUri!);
            return Html(Page("<p>Текст публикации</p><a href='https://boosty.to/other/posts/other'>Другой пост</a><a href='/file.zip' download>Файл</a>"));
        });
        using var getter = new BoostyGetter(AfAuditSupport.Config(handler));
        using var book = await getter.Get(Url);
        var chapter = Assert.Single(book.Chapters);
        Assert.Equal("Публикация", book.Title);
        Assert.Equal(Url, Assert.Single(urls));
        Assert.Contains("Текст публикации", chapter.Content);
        Assert.Contains("Другой пост", chapter.Content);
        Assert.Contains("file.zip", chapter.Content);
    }

    [Fact]
    public async Task PreviewAndDownloadUseSamePostWithoutBlogPagination()
    {
        var handler = new AfAuditSupport.Handler(_ => Html(Page("<p>Текст</p>")));
        var options = new Options { NoChapters = true };
        using var getter = new BoostyGetter(AfAuditSupport.Config(handler, options));
        using var preview = await getter.GetPreview(Url);
        Assert.Empty(preview.Chapters);
        options.NoChapters = false;
        using var book = await getter.Get(Url);
        Assert.Single(book.Chapters);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("locked", "не предоставил доступ")]
    [InlineData("deleted", "удалён")]
    [InlineData("missing", "разметка")]
    [InlineData("empty", "пустое содержимое")]
    [InlineData("login", "страницу входа")]
    [InlineData("blank", "пустую страницу")]
    public async Task UnavailableOrMalformedPostReportsReasonWithoutNullReference(string scenario, string expected)
    {
        var page = scenario switch
        {
            "locked" => Page("<p>Только рекламный отрывок</p>", access: false),
            "deleted" => Page("", deleted: true),
            "missing" => Page("<p>Текст</p>").Replace("article", "section"),
            "empty" => Page("   "),
            "login" => "<form><input type='password'/></form>",
            _ => ""
        };
        var handler = new AfAuditSupport.Handler(_ => Html(page));
        using var getter = new BoostyGetter(AfAuditSupport.Config(handler));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(Url));
        Assert.Contains(expected, error.Message);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task MalformedPostLinkNeverFallsBackToEntireBlog()
    {
        var handler = new AfAuditSupport.Handler(_ => throw new InvalidOperationException("Запрос не ожидался"));
        using var getter = new BoostyGetter(AfAuditSupport.Config(handler));
        await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri("https://boosty.to/test/posts/broken")));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task CancellationBeforePostFetchDoesNotStartNetwork()
    {
        var handler = new AfAuditSupport.Handler(_ => throw new InvalidOperationException("Запрос не ожидался"));
        using var config = AfAuditSupport.Config(handler);
        config.CancellationToken = new CancellationToken(true);
        using var getter = new BoostyGetter(config);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => getter.Get(Url));
        Assert.Equal(0, handler.Calls);
    }

    private static HttpResponseMessage Html(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    [Fact]
    public async Task CancellationInterruptsPostRequest()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        using var config = AfAuditSupport.Config(new PendingHandler(started));
        config.CancellationToken = cancellation.Token;
        using var getter = new BoostyGetter(config);
        var pending = getter.Get(Url);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    private sealed class PendingHandler(TaskCompletionSource started) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Ожидалась отмена");
        }
    }

    private static string Page(string body, bool access = true, bool deleted = false)
        => "<html><h1>Автор</h1><script id='initial-state' type='text/plain'>" +
           System.Text.Json.JsonSerializer.Serialize(new { posts = new { postsList = new { data = new { posts = new[] { new { id = Id, hasAccess = access, isDeleted = deleted } } } } } }) +
           $"</script><div data-post-id='{Id}'><div data-test-id='COMMON_POST_POSTCONTENT:ROOT'><article class='Post-scss--module_content_CHANGED'><h1 data-test-id='COMMON_POST_POSTCONTENT:TITLE'>Публикация</h1>{body}</article></div></div></html>";
}
