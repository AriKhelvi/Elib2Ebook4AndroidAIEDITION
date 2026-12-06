using System.Net;
using E2E.Droid.Services;
using Elib2Ebook.ExternalServices.Jaomix;

namespace ServiceTests;

public class JaomixChallengeTests
{
    private static readonly Uri Chapter = new("https://jaomix.ru/test/chapter-2/");

    [Fact]
    public async Task WaitsForExplicitOpenAndAppliesCookiesOnlyToItsPendingRequest()
    {
        var browser = new Browser();
        var service = new JaomixChallengeService(browser);
        var challenge = NewChallenge();
        IReadOnlyList<Cookie> applied = null;
        var wait = service.WaitForResolutionAsync(challenge, () => [new("sid", "a", "/")], value => applied = value, default);
        Assert.Equal(challenge.Id, service.Current.Id);
        Assert.Equal(0, browser.Calls);
        await service.OpenAsync(Guid.NewGuid());
        Assert.Equal(0, browser.Calls);
        var opening = service.OpenAsync(challenge.Id);
        Assert.Equal(1, browser.Calls);
        Assert.True(service.Current.BrowserOpen);
        await service.OpenAsync(challenge.Id);
        Assert.Equal(1, browser.Calls);
        browser.Finish.SetResult([new("clearance", "ok", Chapter.AbsolutePath)]);
        await opening;
        Assert.True(await wait);
        Assert.Equal("ok", Assert.Single(applied).Value);
        Assert.Null(service.Current);
    }

    [Fact]
    public async Task CancelledOldBrowserCannotApplyCookiesToNewAccountOrJob()
    {
        var browser = new Browser(); // Специально игнорирует токен отмены, имитируя поздний native callback.
        var service = new JaomixChallengeService(browser);
        var old = NewChallenge();
        var oldApplied = false;
        var newApplied = false;
        var waiting = service.WaitForResolutionAsync(old, () => [], _ => oldApplied = true, default);
        var opening = service.OpenAsync(old.Id);
        service.Cancel(old.Id);
        Assert.False(await waiting);
        var next = NewChallenge();
        var nextWaiting = service.WaitForResolutionAsync(next, () => [], _ => newApplied = true, default);
        browser.Finish.SetResult([new("sid", "old", "/")]);
        await opening;
        Assert.False(oldApplied);
        Assert.False(newApplied);
        Assert.Equal(next.Id, service.Current.Id);
        service.Cancel(next.Id);
        Assert.False(await nextWaiting);
    }

    [Fact]
    public async Task JobCancellationClearsPromptWithoutSavingCookies()
    {
        using var cancellation = new CancellationTokenSource();
        var service = new JaomixChallengeService(new Browser());
        var applied = false;
        var waiting = service.WaitForResolutionAsync(NewChallenge(), () => [], _ => applied = true, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Null(service.Current);
        Assert.False(applied);
    }

    [Fact]
    public void BrowserCookieMismatchIsRejectedAndNeverOverwritten()
    {
        var session = new JaomixChallengeSession(Chapter, [new("sid", "selected-account", "/")]);
        Assert.True(session.NeedsSeed(_ => null));
        Assert.False(session.NeedsSeed(_ => "sid=selected-account"));
        Assert.Throws<InvalidOperationException>(() => session.NeedsSeed(_ => "sid=other-account"));
        Assert.Equal("selected-account", Assert.Single(session.SeedCookies).Value);
    }

    [Fact]
    public void UpdatedCookieKeepsItsPathAndUnknownCookieIsLimitedToStoppedChapter()
    {
        var session = new JaomixChallengeSession(Chapter, [new("sid", "same", "/") { HttpOnly = true, Secure = true },
            new("unrelated", "keep", "/other/")]);
        var result = session.Complete(Chapter, "sid=same; challenge=passed");
        Assert.Equal("/", result.Single(cookie => cookie.Name == "sid").Path);
        Assert.True(result.Single(cookie => cookie.Name == "sid").HttpOnly);
        Assert.Equal(Chapter.AbsolutePath, result.Single(cookie => cookie.Name == "challenge").Path);
        Assert.Equal("keep", result.Single(cookie => cookie.Name == "unrelated").Value);
    }

    [Fact]
    public void SameNameCookieWithDifferentPathsCannotBeSilentlyCollapsed()
    {
        var session = new JaomixChallengeSession(Chapter, [new("sid", "root", "/"), new("sid", "narrow", "/test/")]);
        Assert.Throws<InvalidOperationException>(() => session.Complete(Chapter, "sid=changed; sid=root"));
        var unchanged = session.Complete(Chapter, "sid=narrow; sid=root");
        Assert.Equal(2, unchanged.Count);
    }

    [Fact]
    public void NewCookieCanReachOtherChaptersOnlyWhenBrowserConfirmsItsRootVisibility()
    {
        var session = new JaomixChallengeSession(Chapter, []);
        var root = session.Complete(Chapter, "clearance=root", _ => "clearance=root");
        Assert.Equal("/", Assert.Single(root).Path);
        var scoped = session.Complete(Chapter, "clearance=chapter", uri => uri.AbsolutePath == Chapter.AbsolutePath ? "clearance=chapter" : "");
        Assert.Equal(Chapter.AbsolutePath, Assert.Single(scoped).Path);
    }

    [Theory]
    [InlineData("https://jaomix.ru/test/chapter-2/", true)]
    [InlineData("https://jaomix.ru/test/chapter-2/?captcha=1", true)]
    [InlineData("https://jaomix.ru/test/chapter-3/", false)]
    [InlineData("https://jaomix.ru/wp-login.php", false)]
    [InlineData("https://jaomix.ru/test/chapter-2/?action=logout", false)]
    [InlineData("https://jaomix.ru.attacker/test/chapter-2/", false)]
    [InlineData("http://jaomix.ru/test/chapter-2/", false)]
    public void OnlyStoppedChapterMayBeShown(string url, bool expected)
        => Assert.Equal(expected, new JaomixChallengeSession(Chapter, []).AllowsPage(new Uri(url)));

    [Fact]
    public void ManualWidgetResourcesAreAllowedButAccountRequestsAreBlocked()
    {
        Assert.True(JaomixChallengeSession.AllowsResource(new("https://newassets.hcaptcha.com/captcha/v1.js")));
        Assert.True(JaomixChallengeSession.AllowsResource(new("https://jaomix.ru/wp-admin/admin-ajax.php")));
        Assert.False(JaomixChallengeSession.AllowsResource(new("https://jaomix.ru/wp-login.php")));
        Assert.False(JaomixChallengeSession.AllowsResource(new("https://hcaptcha.com.attacker/test")));
    }

    private static JaomixCaptchaChallenge NewChallenge() => new(Guid.NewGuid(), Chapter, "Глава 2", 1);
    private sealed class Browser : IJaomixChallengeBrowser
    {
        public int Calls { get; private set; }
        public TaskCompletionSource<IReadOnlyList<Cookie>> Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IReadOnlyList<Cookie>> ResolveAsync(JaomixCaptchaChallenge challenge, IReadOnlyList<Cookie> cookies, CancellationToken ct)
        {
            Calls++;
            return Finish.Task;
        }
    }
}
