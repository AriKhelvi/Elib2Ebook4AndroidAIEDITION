using System.Net;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.Freedom.Getters;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class FreedomAuthorizationTests
{
    private const string BookUrl = "https://ifreedom.su/ranobe/test/";
    private const string LoggedIn = "<html><body class='home logged-in page'><p>Личный кабинет</p></body></html>";
    private const string LoginForm = "<form id='loginform' action='https://ifreedom.su/auth/' method='post'>"
        + "<input name='log' type='text'><input name='pwd' type='password'>"
        + "<input type='hidden' name='testcookie' value='1'><input name='aio_special_field' value=''>"
        + "<input type='hidden' name='redirect_to' value='https://ifreedom.su/'></form>";
    private const string LoginNotice = "<a href='/auth/?redirect_to=%2Fchapter%2F2'><div class='nav-subtitle'>"
        + "Для полного прочтения главы, пожалуйста, авторизуйтесь.</div></a>";

    [Fact]
    public async Task PasswordLoginUsesOfficialFormAndConfirmedSessionBeforeLoadingBook()
    {
        using var fixture = new Fixture(new Options { Login = "reader+one@example.test", Password = "private&password=42", NoImage = true });
        using var getter = new FreedomGetter(fixture.Config);
        await getter.Authorize();
        using var book = await getter.Get(new Uri(BookUrl));

        Assert.Equal("reader+one@example.test", fixture.PostedFields["log"]);
        Assert.Equal("private&password=42", fixture.PostedFields["pwd"]);
        Assert.Equal("1", fixture.PostedFields["testcookie"]);
        Assert.Equal("https://ifreedom.su/", fixture.PostedFields["redirect_to"]);
        Assert.Equal("", fixture.PostedFields.GetValueOrDefault("aio_special_field", ""));
        Assert.Equal(["GET /auth/", "POST /auth/", "GET /", "GET /ranobe/test/", "GET /chapter/1"], fixture.Requests);
        Assert.Contains("Полный текст", Assert.Single(book.Chapters).Content);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task RejectedLoginOrCookieWithoutAuthenticatedPageNeverReachesBook(bool issueCookie, bool authenticatedPage)
    {
        using var fixture = new Fixture(new Options { Login = "reader", Password = "private-password" })
            { IssueCookie = issueCookie, AuthenticatedPage = authenticatedPage };
        using var getter = new FreedomGetter(fixture.Config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(getter.Authorize);
        Assert.DoesNotContain("private", error.ToString());
        Assert.DoesNotContain("/ranobe/test/", string.Join("\n", fixture.Requests));
        Assert.Single(fixture.Requests, item => item.StartsWith("POST ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("<div class='g-recaptcha' data-sitekey='public-key'></div>")]
    [InlineData("<div class='g-recaptcha-wrap'><div class='g-recaptcha'></div></div>")]
    public async Task InteractiveCaptchaIsNotSubmittedAsEmptySuccessfulLogin(string captcha)
    {
        using var fixture = new Fixture(new Options { Login = "reader", Password = "private-password" })
            { Form = LoginForm.Replace("</form>", captcha + "</form>", StringComparison.Ordinal) };
        using var getter = new FreedomGetter(fixture.Config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(getter.Authorize);
        Assert.Contains("браузер", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["GET /auth/"], fixture.Requests);
    }

    [Theory]
    [InlineData("https://another.example/auth/")]
    [InlineData("http://ifreedom.su/auth/")]
    public async Task PasswordNeverGoesToForeignOrInsecureForm(string action)
    {
        using var fixture = new Fixture(new Options { Login = "reader", Password = "private-password" })
            { Form = LoginForm.Replace("action='https://ifreedom.su/auth/'", "action='" + action + "'", StringComparison.Ordinal) };
        using var getter = new FreedomGetter(fixture.Config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(getter.Authorize);
        Assert.DoesNotContain("private", error.ToString());
        Assert.Equal(["GET /auth/"], fixture.Requests);
    }

    [Fact]
    public async Task BrowserSessionTakesPrecedenceOverPasswordAndDoesNotSubmitForm()
    {
        using var fixture = new Fixture(BrowserOptions());
        using var getter = new FreedomGetter(fixture.Config);
        // Также защищаем CLI-вызов Authorize: Android вызывает отдельный AuthorizeBrowserSession.
        await getter.Authorize();
        using var book = await getter.Get(new Uri(BookUrl));
        Assert.Equal(["GET /", "GET /ranobe/test/", "GET /chapter/1"], fixture.Requests);
        Assert.Empty(fixture.PostedFields);
        Assert.Contains("Полный текст", Assert.Single(book.Chapters).Content);
    }

    [Fact]
    public async Task ExpiredBrowserSessionStopsBeforeBookInsteadOfFallingBackToPassword()
    {
        using var fixture = new Fixture(BrowserOptions()) { AuthenticatedPage = false };
        using var getter = new FreedomGetter(fixture.Config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(getter.AuthorizeBrowserSession);
        Assert.DoesNotContain("private", error.ToString());
        Assert.Equal(["GET /"], fixture.Requests);
    }

    [Fact]
    public async Task SessionExpiringDuringDownloadStopsAtFirstTruncatedChapter()
    {
        using var fixture = new Fixture(BrowserOptions())
        {
            Toc = Toc("<a href='/chapter/3'>Третья</a>", "<a href='/chapter/2'>Вторая</a>", "<a href='/chapter/1'>Первая</a>"),
            Chapter = path => "<div class='chapter-content'><p>Начало главы.</p>" + (path == "/chapter/2" ? LoginNotice : "") + "</div>"
        };
        using var getter = new FreedomGetter(fixture.Config);
        await getter.AuthorizeBrowserSession();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri(BookUrl)));
        Assert.Contains("только часть главы", error.Message);
        Assert.Contains("Неполная книга не сохранена", error.Message);
        Assert.Equal(["GET /", "GET /ranobe/test/", "GET /chapter/1", "GET /chapter/2"], fixture.Requests);
    }

    [Theory]
    [InlineData("<p>&nbsp; \n<br></p><span></span>")]
    [InlineData("<div class='adv-banner'>Реклама</div><script>loadChapter()</script><style>p{color:red}</style>")]
    [InlineData("<template><p>Шаблон для загрузки</p></template><a id='chapter-start'></a>")]
    public async Task EmptyChapterAfterFullChapterStopsBeforeReturningIncompleteBook(string empty)
    {
        using var fixture = new Fixture(new Options { NoImage = true })
        {
            Toc = Toc("<a href='/chapter/3'>Третья</a>", "<a href='/chapter/2'>Вторая</a>", "<a href='/chapter/1'>Первая</a>"),
            Chapter = path => "<div class='chapter-content'>" + (path == "/chapter/2" ? empty : "<p>Полный текст.</p>") + "</div>"
        };
        using var getter = new FreedomGetter(fixture.Config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri(BookUrl)));
        Assert.Contains("пустую главу", error.Message);
        Assert.Contains("Неполная книга не сохранена", error.Message);
        Assert.Equal(["GET /ranobe/test/", "GET /chapter/1", "GET /chapter/2"], fixture.Requests);
    }

    [Fact]
    public async Task ImageOnlyChapterIsPreservedWhenItsImageWasLoaded()
    {
        using var fixture = new Fixture(new Options { NoImage = false })
        {
            Chapter = _ => "<div class='chapter-content'><img src='data:image/png;base64,iVBORw0KGgo='></div>"
        };
        using var getter = new FreedomGetter(fixture.Config);
        using var book = await getter.Get(new Uri(BookUrl));
        var chapter = Assert.Single(book.Chapters);
        Assert.Single(chapter.Images);
        Assert.Contains("<img", chapter.Content);
    }

    [Fact]
    public async Task ImageOnlyChapterCannotBecomeEmptyAfterImageRemoval()
    {
        using var fixture = new Fixture(new Options { NoImage = true })
        {
            Chapter = _ => "<div class='chapter-content'><img src='/image.png'></div>"
        };
        using var getter = new FreedomGetter(fixture.Config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri(BookUrl)));
        Assert.Contains("пустую главу", error.Message);
        Assert.Equal(["GET /ranobe/test/", "GET /chapter/1"], fixture.Requests);
    }

    [Fact]
    public async Task GuestCanReadPublicChapterWithoutOpeningLoginForm()
    {
        using var fixture = new Fixture(new Options { NoImage = true });
        using var getter = new FreedomGetter(fixture.Config);
        await getter.Authorize();
        using var book = await getter.Get(new Uri(BookUrl));
        Assert.Single(book.Chapters);
        Assert.Equal(["GET /ranobe/test/", "GET /chapter/1"], fixture.Requests);
    }

    [Fact]
    public async Task SelectedPaidChapterIsDetectedBeforeLoadingAnyText()
    {
        using var fixture = new Fixture(new Options { Start = 1, End = 2, NoImage = true })
        {
            Toc = Toc("<a href='/chapter/3'>Третья</a>", "<a href='/podpiska/'>Вторая</a>", "<a href='/chapter/1'>Первая</a>")
        };
        using var getter = new FreedomGetter(fixture.Config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri(BookUrl)));
        Assert.Contains("подписки", error.Message);
        Assert.Equal(["GET /ranobe/test/"], fixture.Requests);
    }

    [Fact]
    public async Task MetadataOnlyDoesNotRequireAccessToSelectedChapters()
    {
        using var fixture = new Fixture(new Options { NoChapters = true, NoImage = true })
            { Toc = Toc("<a href='/podpiska/'>Платная</a>") };
        using var getter = new FreedomGetter(fixture.Config);
        using var book = await getter.Get(new Uri(BookUrl));
        Assert.Equal("Книга", book.Title);
        Assert.Empty(book.Chapters);
        Assert.Equal(["GET /ranobe/test/"], fixture.Requests);
    }

    [Fact]
    public async Task NoticeWordsInsideStoryArePreservedWithMarkupAndFootnoteLinks()
    {
        const string content = "<p>Герой прочитал: Для полного прочтения главы, пожалуйста, авторизуйтесь.</p>"
            + "<blockquote>Для чтения купите главу.</blockquote><p>Текст <em>выделения</em> <a href='#note-1'>1</a></p>"
            + "<div id='note-1'>Примечание.</div>";
        using var fixture = new Fixture(new Options { NoImage = true })
            { Chapter = _ => "<div class='chapter-content'>" + content + "</div>" };
        using var getter = new FreedomGetter(fixture.Config);
        using var book = await getter.Get(new Uri(BookUrl));
        Assert.Equal(content, Assert.Single(book.Chapters).Content);
    }

    [Theory]
    [InlineData("<div class='single-notice'>Для чтения\n купите&nbsp;главу.</div>", "требует покупки")]
    [InlineData("<a href='/auth/'><div class='nav-subtitle'>ДЛЯ ПОЛНОГО ПРОЧТЕНИЯ ГЛАВЫ, пожалуйста,\nАВТОРИЗУЙТЕСЬ.</div></a>", "требует входа")]
    public async Task RealNoticeContainersHandleWhitespaceAndCaseWithoutImportingStub(string notice, string expected)
    {
        using var fixture = new Fixture(new Options { NoImage = true })
            { Chapter = _ => "<div class='chapter-content'><p>Начало.</p>" + notice + "</div>" };
        using var getter = new FreedomGetter(fixture.Config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri(BookUrl)));
        Assert.Contains(expected, error.Message);
    }

    private static string Toc(params string[] links) => "<div class='book-info'><h1>Книга</h1></div><div class='chapterlinks'>"
        + string.Concat(links.Select(link => "<div class='chapterinfo'>" + link + "</div>")) + "</div>";

    private static Options BrowserOptions()
    {
        var session = new BrowserSiteSession
        {
            SiteOrigin = "https://ifreedom.su",
            Scopes = [new BrowserSessionScope { Origin = "https://ifreedom.su", Cookie = "wordpress_logged_in_test=private-browser-cookie" }]
        };
        return new Options
        {
            NoImage = true, Login = "must-not-be-used", Password = "private-password",
            SiteSession = new(BrowserSiteSession.Kind, session.Serialize(), "ifreedom.su")
        };
    }

    private sealed class Fixture : IDisposable
    {
        public BookGetterConfig Config { get; }
        public List<string> Requests { get; } = [];
        public Dictionary<string, string> PostedFields { get; } = [];
        public string Form { get; init; } = LoginForm;
        public bool IssueCookie { get; init; } = true;
        public bool AuthenticatedPage { get; init; } = true;
        public string Toc { get; init; } = FreedomAuthorizationTests.Toc("<a href='/chapter/1'>Первая</a>");
        public Func<string, string> Chapter { get; init; } = _ => "<div class='chapter-content'><p>Полный текст.</p></div>";

        public Fixture(Options options) => Config = AfAuditSupport.Config(new Handler(this), options);
        public void Dispose() => Config.Dispose();

        private sealed class Handler(Fixture fixture) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Assert.Equal("https", request.RequestUri.Scheme);
                Assert.Equal("ifreedom.su", request.RequestUri.IdnHost);
                var path = request.RequestUri.AbsolutePath;
                fixture.Requests.Add(request.Method + " " + path);
                string html;
                if (request.Method == HttpMethod.Post)
                {
                    Assert.Equal("/auth/", path);
                    var fields = await request.Content.ReadAsStringAsync(ct);
                    foreach (var field in fields.Split('&'))
                    {
                        var pair = field.Split('=', 2);
                        fixture.PostedFields[Decode(pair[0])] = pair.Length == 2 ? Decode(pair[1]) : "";
                    }
                    if (fixture.IssueCookie)
                        fixture.Config.CookieContainer.Add(new Uri("https://ifreedom.su/"), new Cookie("wordpress_logged_in_test", "private-password-cookie", "/"));
                    html = fixture.IssueCookie ? LoggedIn : "<div id='login_error'>private-server-error</div>" + fixture.Form;
                }
                else html = path switch
                {
                    "/auth/" => fixture.Form,
                    "/" => fixture.AuthenticatedPage ? LoggedIn : "<html><body>Гость</body></html>",
                    "/ranobe/test/" => fixture.Toc,
                    _ when path.StartsWith("/chapter/", StringComparison.Ordinal) => fixture.Chapter(path),
                    _ => throw new InvalidOperationException("Неожиданный запрос")
                };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html), RequestMessage = request };
            }
            private static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));
        }
    }
}
