using System.Net;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.ExternalServices.Boovel;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class BoovellAuthorizationTests
{
    private static readonly Uri Site = new("https://boovell.ru/");
    private const string LoggedIn = "<html><body class='home logged-in wp-theme-fictioneer'><p>Профиль</p></body></html>";
    private const string Form = "<form id='loginform' action='https://boovell.ru/login/' method='post'>"
        + "<input name='log' type='text'><input name='pwd' type='password'>"
        + "<input type='hidden' name='testcookie' value='1'><input type='hidden' name='cache-control' value='0'>"
        + "<input type='hidden' name='social' value='0'><input type='hidden' name='redirect_to' value='https://boovell.ru/wp-admin/'>"
        + "<input type='submit' name='wp-submit' value='Войти'></form>";

    [Fact]
    public async Task OfficialPasswordFormRequiresCookieAndSubsequentServerConfirmation()
    {
        using var fixture = new Fixture(PasswordOptions());
        using var getter = new BoovelGetter(fixture.Config);
        await getter.Authorize();
        Assert.Equal(["GET /login/", "POST /login/", "GET /"], fixture.Requests);
        Assert.Equal("private+reader@example.test", fixture.PostedFields["log"]);
        Assert.Equal("private&password=42", fixture.PostedFields["pwd"]);
        Assert.Equal("https://boovell.ru/", fixture.PostedFields["redirect_to"]);
        Assert.Equal("1", fixture.PostedFields["testcookie"]);
        Assert.Equal("0", fixture.PostedFields["cache-control"]);
        Assert.Equal("0", fixture.PostedFields["social"]);
        Assert.Equal("Войти", fixture.PostedFields["wp-submit"]);
        Assert.Equal("forever", fixture.PostedFields["rememberme"]);
        Assert.DoesNotContain("private", string.Join("\n", fixture.Logger.Messages));
    }

    [Theory]
    [InlineData("<div id='attention' class='capcha'><img class='capcha_image' src='/captcha.png'><button class='rotate'>Повернуть</button></div>")]
    [InlineData("<div class='g-recaptcha' data-sitekey='public-site-key'></div>")]
    public async Task CaptchaIsLeftToBrowserAndPasswordIsNotSubmitted(string challenge)
    {
        using var fixture = new Fixture(PasswordOptions()) { LoginHtml = Form.Replace("</form>", challenge + "</form>") };
        using var getter = new BoovelGetter(fixture.Config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(getter.Authorize);
        Assert.Contains("Перехватить токен", error.Message);
        Assert.Equal(["GET /login/"], fixture.Requests);
        Assert.Empty(fixture.PostedFields);
        Assert.DoesNotContain("private", error.ToString());
    }

    [Theory]
    [InlineData("https://foreign.example/login/")]
    [InlineData("http://boovell.ru/login/")]
    [InlineData("https://boovell.ru:8443/login/")]
    [InlineData("https://boovell.ru/collect-password/")]
    [InlineData("https://boovell.ru/login/?redirect_to=https://foreign.example/")]
    public async Task UnsuitableFormNeverReceivesCredentials(string action)
    {
        using var fixture = new Fixture(PasswordOptions()) { LoginHtml = Form.Replace("https://boovell.ru/login/", action) };
        using var getter = new BoovelGetter(fixture.Config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(getter.Authorize);
        Assert.Equal(["GET /login/"], fixture.Requests);
        Assert.Empty(fixture.PostedFields);
        Assert.DoesNotContain("private", error.ToString());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Http200AloneOrOnlyCookieNeverConfirmsLogin(bool cookie, bool page)
    {
        using var fixture = new Fixture(PasswordOptions()) { IssueCookie = cookie, HomeHtml = page ? LoggedIn : "<body>Гость</body>" };
        using var getter = new BoovelGetter(fixture.Config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(getter.Authorize);
        Assert.Contains("не подтвердил вход", error.Message);
        Assert.Single(fixture.Requests, item => item.StartsWith("POST ", StringComparison.Ordinal));
        Assert.DoesNotContain("private", error.ToString());
    }

    [Fact]
    public async Task ServerLoginErrorIsNotCopiedIntoExceptionOrRetried()
    {
        using var fixture = new Fixture(PasswordOptions()) { PostHtml = "<div id='login_error'>private-password rejected</div>" + Form };
        using var getter = new BoovelGetter(fixture.Config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(getter.Authorize);
        Assert.Equal(["GET /login/", "POST /login/"], fixture.Requests);
        Assert.DoesNotContain("private", error.ToString());
        Assert.DoesNotContain("private", string.Join("\n", fixture.Logger.Messages));
    }

    [Fact]
    public async Task BrowserSessionPreventsPasswordLoginEvenWhenBothArePresent()
    {
        var options = PasswordOptions();
        options.SiteSession = new(BrowserSiteSession.Kind, Snapshot().Serialize(), "boovell.ru");
        using var fixture = new Fixture(options);
        using var getter = new BoovelGetter(fixture.Config);
        await getter.Authorize();
        Assert.Equal(["GET /"], fixture.Requests);
        Assert.Empty(fixture.PostedFields);
    }

    [Fact]
    public async Task InvalidBrowserSessionDoesNotFallBackToPassword()
    {
        var options = PasswordOptions();
        options.SiteSession = new(BrowserSiteSession.Kind, Snapshot().Serialize(), "boovell.ru");
        using var fixture = new Fixture(options) { HomeHtml = "<body><a data-logout-url='/login/?action=logout'>Вход</a></body>" };
        using var getter = new BoovelGetter(fixture.Config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(getter.AuthorizeBrowserSession);
        Assert.Equal(["GET /"], fixture.Requests);
        Assert.Empty(fixture.PostedFields);
        Assert.DoesNotContain("private", error.ToString());
    }

    [Fact]
    public async Task GuestAuthorizationDoesNotSpendRequests()
    {
        using var fixture = new Fixture(new Options());
        using var getter = new BoovelGetter(fixture.Config);
        await getter.Authorize();
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task CommentCaptchaOnAuthenticatedPostResponseDoesNotRejectSuccessfulLogin()
    {
        var page = LoggedIn.Replace("</body>", "<form id='commentform'><div class='g-recaptcha'></div></form></body>");
        using var fixture = new Fixture(PasswordOptions()) { PostHtml = page, HomeHtml = page };
        using var getter = new BoovelGetter(fixture.Config);
        await getter.Authorize();
        Assert.Equal(["GET /login/", "POST /login/", "GET /"], fixture.Requests);
    }

    [Theory]
    [InlineData("login")]
    [InlineData("post")]
    [InlineData("verify")]
    [InlineData("browser")]
    public async Task CoreAuthorizationBoundsEveryResponseBodyAndDoesNotRetryPassword(string stage)
    {
        var stream = new StalledStream();
        var calls = new List<string>();
        var options = PasswordOptions();
        if (stage == "browser") options.SiteSession = new(BrowserSiteSession.Kind, Snapshot().Serialize(), "boovell.ru");
        BookGetterConfig config = null;
        using (config = AfAuditSupport.Config(new AfAuditSupport.Handler(request =>
        {
            var post = request.Method == HttpMethod.Post;
            calls.Add(request.Method + " " + request.RequestUri.AbsolutePath);
            if (post) config.CookieContainer.Add(Site, new Cookie("wordpress_logged_in_test", "private-cookie", "/"));
            var stalled = stage == "login" && !post && request.RequestUri.AbsolutePath == "/login/"
                || stage == "post" && post || (stage is "verify" or "browser") && request.RequestUri.AbsolutePath == "/";
            return stalled ? new(HttpStatusCode.OK) { Content = new StreamContent(stream) }
                : Html(!post && request.RequestUri.AbsolutePath == "/login/" ? Form : LoggedIn);
        }), options))
        {
            config.Client.Timeout = TimeSpan.FromMilliseconds(100);
            using var getter = new BoovelGetter(config);
            var error = await Assert.ThrowsAsync<TaskCanceledException>(() => getter.Authorize().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsType<TimeoutException>(error.InnerException);
            Assert.False(config.CancellationToken.IsCancellationRequested);
            Assert.True(stream.Disposed);
            Assert.InRange(calls.Count(item => item.StartsWith("POST ", StringComparison.Ordinal)), 0, 1);
            Assert.DoesNotContain("private", error.ToString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CoreBodyUserCancellationKeepsOriginalTokenAndDisposesResponse(bool browser)
    {
        var stream = new StalledStream();
        var options = PasswordOptions();
        if (browser) options.SiteSession = new(BrowserSiteSession.Kind, Snapshot().Serialize(), "boovell.ru");
        using var cancel = new CancellationTokenSource();
        using var config = AfAuditSupport.Config(new AfAuditSupport.Handler(_ => new(HttpStatusCode.OK) { Content = new StreamContent(stream) }), options);
        config.CancellationToken = cancel.Token;
        using var getter = new BoovelGetter(config);
        var authorization = getter.Authorize();
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => authorization);
        Assert.Equal(cancel.Token, error.CancellationToken);
        Assert.Null(error.InnerException);
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task BodyDeadlineStartsAfterRequestPolicyQueueAndPreservesCustomDelay()
    {
        var clock = TimeSpan.Zero;
        var waits = new List<TimeSpan>();
        async Task Wait(TimeSpan delay, CancellationToken ct)
        {
            waits.Add(delay);
            // Реальное ожидание длиннее секундного бюджета тела; логические часы изображают 120 с.
            await Task.Delay(TimeSpan.FromMilliseconds(1200), ct);
            clock += delay;
        }
        var policy = new SiteRequestPolicy(() => clock, Wait);
        var pacer = new RequestPacer(() => TimeSpan.FromSeconds(120), () => clock, Wait, policy);
        await pacer.SendAsync(() => Task.FromResult(0), CancellationToken.None, Site);
        var options = PasswordOptions();
        options.Timeout = 1;
        options.Delay = 120;
        options.SiteSession = new(BrowserSiteSession.Kind, Snapshot().Serialize(), "boovell.ru");
        using var config = AfAuditSupport.Config(new RequestPolicyHandler(pacer, null, new AfAuditSupport.Handler(_ => Html(LoggedIn))), options);
        config.Client.Timeout = Timeout.InfiniteTimeSpan;
        using var getter = new BoovelGetter(config);
        await getter.AuthorizeBrowserSession().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(120), Assert.Single(waits));
    }

    [Theory]
    [InlineData(307)]
    [InlineData(308)]
    public async Task RedirectCannotForwardPasswordBodyToForeignOrigin(int status)
    {
        var requests = new List<string>();
        var clock = TimeSpan.Zero;
        Task Wait(TimeSpan delay, CancellationToken _) { clock += delay; return Task.CompletedTask; }
        var sitePolicy = new SiteRequestPolicy(() => clock, Wait);
        var pacer = new RequestPacer(() => TimeSpan.Zero, () => clock, Wait, sitePolicy);
        var logger = new SafeLogger();
        using var config = AfAuditSupport.Config(new RequestPolicyHandler(pacer, logger, new AfAuditSupport.Handler(request =>
        {
            Assert.Equal("boovell.ru", request.RequestUri.IdnHost);
            requests.Add(request.Method + " " + request.RequestUri.AbsolutePath);
            if (request.Method == HttpMethod.Get) return Html(Form);
            var response = new HttpResponseMessage((HttpStatusCode)status);
            response.Headers.Location = new Uri("https://foreign.example/collect");
            return response;
        })), PasswordOptions(), logger);
        using var getter = new BoovelGetter(config);
        var error = await Assert.ThrowsAsync<HttpRequestException>(getter.Authorize);
        Assert.Equal(["GET /login/", "POST /login/"], requests);
        Assert.DoesNotContain("private", string.Join("\n", logger.Messages) + error);
    }

    [Fact]
    public async Task BrowserCaptureSendsOnlyOwnOriginCookiesAndRequiresLiveServerMarker()
    {
        using var client = new HttpClient(new AfAuditSupport.Handler(request =>
        {
            Assert.Equal(Site, request.RequestUri);
            Assert.Equal("wordpress_logged_in_test=private-browser-cookie", string.Join("; ", request.Headers.GetValues("Cookie")));
            Assert.True(request.Headers.CacheControl.NoCache);
            Assert.True(request.Headers.CacheControl.NoStore);
            Assert.Equal("test-browser", request.Headers.UserAgent.ToString());
            return Html(LoggedIn);
        }));
        var snapshot = Snapshot() with
        {
            UserAgent = "test-browser",
            Scopes = [Snapshot().Scopes[0], new BrowserSessionScope { Origin = "https://foreign.example", Cookie = "private_foreign=must-not-leak" }]
        };
        await WordPressAuthorization.ValidateBrowserSessionAsync(client, snapshot, Site, "/login/", CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaptureReturnsServerRotatedCookieAndPreservesUnrelatedScope(bool renameCookie)
    {
        using var client = new HttpClient(new AfAuditSupport.Handler(_ =>
        {
            var response = Html(LoggedIn);
            if (renameCookie) response.Headers.TryAddWithoutValidation("Set-Cookie", "wordpress_logged_in_test=; Path=/; Max-Age=0; Secure");
            response.Headers.TryAddWithoutValidation("Set-Cookie", (renameCookie ? "wordpress_logged_in_new" : "wordpress_logged_in_test") + "=private-rotated-cookie; Path=/; Secure; HttpOnly");
            return response;
        }));
        var other = new BrowserSessionScope { Origin = "https://foreign.example", Cookie = "private_foreign=unchanged" };
        var snapshot = Snapshot() with { Scopes = [Snapshot().Scopes[0], other] };
        var refreshed = await WordPressAuthorization.ValidateBrowserSessionAsync(client, snapshot, Site, "/login/", CancellationToken.None);
        Assert.Equal((renameCookie ? "wordpress_logged_in_new" : "wordpress_logged_in_test") + "=private-rotated-cookie",
            Assert.Single(refreshed.Scopes, scope => scope.Origin == "https://boovell.ru").Cookie);
        Assert.Equal(other.Cookie, Assert.Single(refreshed.Scopes, scope => scope.Origin == other.Origin).Cookie);
        Assert.Contains("private-browser-cookie", snapshot.Scopes[0].Cookie);
    }

    [Theory]
    [InlineData("<html><body>Гость</body></html>", false)]
    [InlineData("<body class='logged-in'><form id='loginform'></form></body>", false)]
    [InlineData("<body class='logged-in'><div id='login_error'>private</div></body>", false)]
    [InlineData(LoggedIn, true)]
    public async Task CaptureRejectsGuestOrServerDeletedCookie(string page, bool deleteCookie)
    {
        using var client = new HttpClient(new AfAuditSupport.Handler(_ =>
        {
            var response = Html(page);
            if (deleteCookie) response.Headers.TryAddWithoutValidation("Set-Cookie", "wordpress_logged_in_test=; Path=/; Max-Age=0; Secure");
            return response;
        }));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WordPressAuthorization.ValidateBrowserSessionAsync(client, Snapshot(), Site, "/login/", CancellationToken.None));
        Assert.DoesNotContain("private", error.ToString());
    }

    [Theory]
    [InlineData("https://foreign.example", "wordpress_logged_in_test=private-browser-cookie")]
    [InlineData("https://boovell.ru", "wordpress_test_cookie=1")]
    public async Task CaptureRejectsWrongSiteOrGuestCookieBeforeSending(string origin, string cookie)
    {
        var handler = new AfAuditSupport.Handler(_ => throw new InvalidOperationException("Запрос не должен уйти"));
        using var client = new HttpClient(handler);
        var snapshot = new BrowserSiteSession { SiteOrigin = origin, Scopes = [new BrowserSessionScope { Origin = origin, Cookie = cookie }] };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WordPressAuthorization.ValidateBrowserSessionAsync(client, snapshot, Site, "/login/", CancellationToken.None));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("<body class='not-logged-in'>Гость</body>")]
    [InlineData("<body><div class='logged-in'>Чужой узел</div></body>")]
    [InlineData("<body data-logout-url='/login/?action=logout'>Гость</body>")]
    public void GuestFooterOrSubstringCannotConfirmWordPressLogin(string html)
        => Assert.False(WordPressAuthorization.IsAuthenticatedPage(html.AsHtmlDoc()));

    private static Options PasswordOptions() => new() { Login = "private+reader@example.test", Password = "private&password=42", NoImage = true };
    private static BrowserSiteSession Snapshot() => new()
    {
        SiteOrigin = "https://boovell.ru",
        Scopes = [new BrowserSessionScope { Origin = "https://boovell.ru", Cookie = "wordpress_logged_in_test=private-browser-cookie" }]
    };
    private static HttpResponseMessage Html(string html) => new(HttpStatusCode.OK) { Content = new StringContent(html) };

    private sealed class Fixture : IDisposable
    {
        public BookGetterConfig Config { get; }
        public SafeLogger Logger { get; } = new();
        public List<string> Requests { get; } = [];
        public Dictionary<string, string> PostedFields { get; } = [];
        public string LoginHtml { get; init; } = Form;
        public string PostHtml { get; init; } = LoggedIn;
        public string HomeHtml { get; init; } = LoggedIn;
        public bool IssueCookie { get; init; } = true;
        public Fixture(Options options) => Config = AfAuditSupport.Config(new Handler(this), options, Logger);
        public void Dispose() => Config.Dispose();
        private sealed class Handler(Fixture fixture) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Assert.Equal("https", request.RequestUri.Scheme);
                Assert.Equal("boovell.ru", request.RequestUri.IdnHost);
                fixture.Requests.Add(request.Method + " " + request.RequestUri.AbsolutePath);
                string html;
                if (request.Method == HttpMethod.Post)
                {
                    Assert.Equal("/login/", request.RequestUri.AbsolutePath);
                    Assert.Equal(new Uri(Site, "/login/"), request.Headers.Referrer);
                    foreach (var field in (await request.Content.ReadAsStringAsync(ct)).Split('&'))
                    {
                        var pair = field.Split('=', 2);
                        fixture.PostedFields[Decode(pair[0])] = pair.Length == 2 ? Decode(pair[1]) : "";
                    }
                    if (fixture.IssueCookie) fixture.Config.CookieContainer.Add(Site, new Cookie("wordpress_logged_in_test", "private-cookie", "/"));
                    html = fixture.PostHtml;
                }
                else html = request.RequestUri.AbsolutePath switch
                {
                    "/login/" => fixture.LoginHtml,
                    "/" => fixture.HomeHtml,
                    _ => throw new InvalidOperationException("Неожиданный запрос")
                };
                var response = Html(html);
                response.RequestMessage = request;
                return response;
            }
            private static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));
        }
    }

    private sealed class SafeLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception exception, Func<TState, Exception, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    private sealed class StalledStream : Stream
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public override bool CanRead => !Disposed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }
}
