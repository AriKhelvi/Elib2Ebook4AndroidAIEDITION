using System.Net;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.Jaomix;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public class JaomixCaptchaTests
{
    private const string Captcha = "<div class='themeform'><div class='h-captcha'>Проверка</div></div>";
    private static readonly Uri BookUri = new("https://jaomix.ru/test/");

    [Fact]
    public async Task ManualConfirmationResumesOnlyBlockedChapterAndKeepsEarlierContent()
    {
        var requests = new List<string>();
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource<JaomixCaptchaChallenge>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleared = false;
        var handler = new AfAuditSupport.Handler(request =>
        {
            requests.Add(request.RequestUri.AbsolutePath);
            return Html(request.RequestUri.AbsolutePath switch
            {
                "/test/" => Toc,
                "/test/1/" => Chapter("Первый текст"),
                _ => cleared ? Chapter("Второй текст") : Captcha
            });
        });
        using var config = AfAuditSupport.Config(handler, new Options { NoImage = true });
        using var getter = new JaomixGetter(config)
        {
            ResolveCaptchaAsync = async (challenge, ct) =>
            {
                asked.SetResult(challenge);
                var accepted = await confirmation.Task.WaitAsync(ct);
                cleared = accepted;
                return accepted;
            }
        };
        var download = getter.Get(BookUri);
        var pending = await asked.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("/test/2/", pending.ChapterUri.AbsolutePath);
        Assert.Equal(1, pending.Attempt);
        Assert.False(download.IsCompleted);
        Assert.Equal(["/test/", "/test/1/", "/test/2/"], requests);
        confirmation.SetResult(true);
        using var book = await download;
        Assert.Equal(["/test/", "/test/1/", "/test/2/", "/test/2/"], requests);
        Assert.Collection(book.Chapters, chapter => Assert.Contains("Первый текст", chapter.Content),
            chapter => Assert.Contains("Второй текст", chapter.Content));
    }

    [Fact]
    public async Task RepeatedCaptchaIsBoundedAndEachConfirmationHasDifferentIdentity()
    {
        var challenges = new List<JaomixCaptchaChallenge>();
        var handler = new AfAuditSupport.Handler(request => Html(request.RequestUri == BookUri ? Toc : Captcha));
        using var config = AfAuditSupport.Config(handler, new Options { NoImage = true });
        using var getter = new JaomixGetter(config) { ResolveCaptchaAsync = (challenge, _) =>
        {
            challenges.Add(challenge);
            return Task.FromResult(true);
        } };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(BookUri));
        Assert.Contains("двух ручных проверок", error.Message);
        Assert.Equal([1, 2], challenges.Select(challenge => challenge.Attempt));
        Assert.Equal(2, challenges.Select(challenge => challenge.Id).Distinct().Count());
        Assert.Equal(4, handler.Calls); // Карточка + исходная глава + только два ручных повтора.
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationDoesNotStartAnotherRequest(bool cancelToken)
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new AfAuditSupport.Handler(request => Html(request.RequestUri == BookUri ? Toc : Captcha));
        using var config = AfAuditSupport.Config(handler, new Options { NoImage = true });
        config.CancellationToken = cancellation.Token;
        using var getter = new JaomixGetter(config) { ResolveCaptchaAsync = (_, _) =>
        {
            if (cancelToken) cancellation.Cancel();
            return Task.FromResult(cancelToken);
        } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => getter.Get(BookUri));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task CancellationAlsoReleasesCallbackThatIgnoresItsToken()
    {
        using var cancellation = new CancellationTokenSource();
        var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AfAuditSupport.Handler(request => Html(request.RequestUri == BookUri ? Toc : Captcha));
        using var config = AfAuditSupport.Config(handler, new Options { NoImage = true });
        config.CancellationToken = cancellation.Token;
        using var getter = new JaomixGetter(config) { ResolveCaptchaAsync = (_, _) =>
        {
            cancellation.Cancel();
            return waiting.Task;
        } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => getter.Get(BookUri));
        waiting.SetResult(true);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task Http403CaptchaCanBeManuallyResolvedBut429DoesNotOpenBrowser()
    {
        foreach (var status in new[] { HttpStatusCode.Forbidden, HttpStatusCode.TooManyRequests })
        {
            var callbacks = 0;
            var handler = new AfAuditSupport.Handler(request => request.RequestUri == BookUri ? Html(Toc)
                : new(status) { Content = new StringContent(Captcha) });
            using var config = AfAuditSupport.Config(handler, new Options { NoImage = true });
            using var getter = new JaomixGetter(config) { ResolveCaptchaAsync = (_, _) =>
            {
                callbacks++;
                return Task.FromResult(false);
            } };
            if (status == HttpStatusCode.Forbidden)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => getter.Get(BookUri));
            else
                await Assert.ThrowsAsync<HttpRequestException>(() => getter.Get(BookUri));
            Assert.Equal(status == HttpStatusCode.Forbidden ? 1 : 0, callbacks);
            Assert.Equal(2, handler.Calls);
        }
    }

    private const string Toc = "<h1>Книга</h1><div class='columns-toc'><div class='flex-dow-txt'>"
        + "<a href='/test/2/'>Глава 2</a><a href='/test/1/'>Глава 1</a></div></div>";
    private static string Chapter(string text) => "<div class='themeform'><p>" + text + "</p></div>";
    private static HttpResponseMessage Html(string html) => new(HttpStatusCode.OK) { Content = new StringContent(html) };
}
