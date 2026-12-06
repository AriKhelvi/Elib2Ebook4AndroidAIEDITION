using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Http;
using Elib2Ebook.ExternalServices.AuthorToday;
using Elib2Ebook.ExternalServices.BookRiver;
using Elib2Ebook.ExternalServices.Freedlit;
using Elib2Ebook.ExternalServices.Litgorod;
using Elib2Ebook.ExternalServices.Litmarket;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.ExternalServices.Readli;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public class BrowserSessionAdapterTests
{
    [Fact]
    public async Task AuthorTodayExchangesOwnCookieThenUsesProfileIdToDecodeChapter()
    {
        var paths = new List<string>();
        using var config = Create("author.today", request =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri.AbsolutePath == "/account/bearer-token")
            {
                Assert.Equal("https://author.today/", request.Headers.Referrer!.ToString());
                Assert.Contains("session=fake", request.Headers.GetValues("Cookie").Single());
                return AfAuditSupport.Json(new { token = "test-at-token" });
            }
            Assert.Equal("api.author.today", request.RequestUri.Host);
            Assert.Equal("Bearer test-at-token", request.Headers.Authorization!.ToString());
            Assert.False(request.Headers.Contains("Cookie"));
            return request.RequestUri.AbsolutePath switch
            {
                "/v1/account/current-user" => AfAuditSupport.Json(new { id = 765 }),
                "/v1/work/123/details" => AfAuditSupport.Json(new { id = 123, title = "Книга", authorFIO = "Автор", authorUserName = "author", chapters = new[] { new { id = 8, title = "Глава", sortOrder = 1 } } }),
                "/v1/work/123/chapter/many-texts" => AfAuditSupport.Json(new[] { new { id = 8, title = "Глава", IsSuccessful = true, key = "key", text = EncryptForAuthorToday("<p>Полный текст</p>", "765") } }),
                _ => throw new InvalidOperationException("Неожиданный запрос")
            };
        });
        using var getter = new AuthorTodayGetter(config);
        await getter.Init();
        await getter.AuthorizeBrowserSession();
        using var book = await getter.Get(new Uri("https://author.today/work/123"));
        Assert.Contains("Полный текст", Assert.Single(book.Chapters).Content);
        Assert.Equal(4, paths.Count);
        Assert.DoesNotContain(paths, path => path.Contains("login"));
    }

    [Theory]
    [InlineData("{\"token\":\"guest\"}")]
    [InlineData("<html>Войдите</html>")]
    [InlineData("[]")]
    public async Task AuthorTodayDoesNotTreatGuestOrLoginHtmlAsVerified(string response)
    {
        using var config = Create("author.today", _ => new(HttpStatusCode.OK) { Content = new StringContent(response) });
        using var getter = new AuthorTodayGetter(config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.AuthorizeBrowserSession());
        Assert.Contains("не подтвердил вход", error.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task AuthorTodayRejectsMissingProfileId(long id)
    {
        using var config = Create("author.today", request => request.RequestUri!.AbsolutePath == "/account/bearer-token"
            ? AfAuditSupport.Json(new { token = "test-at-token" }) : AfAuditSupport.Json(new { id }));
        using var getter = new AuthorTodayGetter(config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.AuthorizeBrowserSession());
        Assert.Contains("не вернул пользователя", error.Message);
    }

    [Fact]
    public async Task BookriverMapsOnlyItsAuthCookieToOfficialApiBearer()
    {
        using var config = Create("bookriver.ru", request =>
        {
            if (request.RequestUri!.Host == "api.bookriver.ru")
            {
                Assert.Equal("Bearer bookriver-test", request.Headers.Authorization!.ToString());
                Assert.False(request.Headers.Contains("Cookie"));
            }
            else { Assert.Null(request.Headers.Authorization); Assert.False(request.Headers.Contains("Cookie")); }
            return AfAuditSupport.Json(new { });
        }, "authToken=bookriver-test; irrelevant=secret");
        using var getter = new BookriverGetter(config);
        await getter.AuthorizeBrowserSession();
        using var api = await config.Client.GetAsync("https://api.bookriver.ru/api/v1/books/chapters/text/published");
        using var foreign = await config.Client.GetAsync("https://foreign.example/image");
    }

    [Fact]
    public async Task BookriverMissingTokenIsNotReplacedWithGuestLogin()
    {
        using var config = Create("bookriver.ru", _ => throw new InvalidOperationException("Сеть не нужна"));
        using var getter = new BookriverGetter(config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.AuthorizeBrowserSession());
        Assert.Contains("не найден токен", error.Message);
    }

    [Fact]
    public async Task FreedlitUsesRefreshedPrivateJarXsrfInsteadOfStaleCapturedHeader()
    {
        using var config = Create("freedlit.space", request =>
        {
            if (request.RequestUri!.AbsolutePath == "/refresh")
            {
                var response = AfAuditSupport.Json(new { });
                response.Headers.TryAddWithoutValidation("Set-Cookie", "XSRF-TOKEN=fresh%2Btoken; Path=/; Secure");
                return response;
            }
            Assert.Equal("fresh+token", request.Headers.GetValues("X-XSRF-TOKEN").Single());
            return AfAuditSupport.Json(new { });
        }, "XSRF-TOKEN=old; session=fake", new Dictionary<string, string> { ["X-XSRF-TOKEN"] = "old" });
        using var getter = new FreedlitGetter(config);
        using var refresh = await config.Client.GetAsync("https://freedlit.space/refresh");
        typeof(FreedlitGetter).GetMethod("SetToken", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(getter, null);
        using var content = await config.Client.PostAsync("https://freedlit.space/reader/get-content", new StringContent("{}"));
        Assert.Empty(config.CookieContainer.GetAllCookies());
    }

    [Theory]
    [InlineData("litgorod.ru", false)]
    [InlineData("litgorod.ru", true)]
    [InlineData("litmarket.ru", false)]
    [InlineData("litmarket.ru", true)]
    public async Task LaravelInitializersUseCurrentJarWithOrWithoutRepeatedSetCookie(string host, bool refreshed)
    {
        using var config = Create(host, request =>
        {
            if (request.RequestUri!.AbsolutePath == "/")
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<meta name='csrf-token' content='fresh-csrf'>") };
                if (refreshed) response.Headers.TryAddWithoutValidation("Set-Cookie", "XSRF-TOKEN=rotated%2Bxsrf; Path=/; Secure");
                return response;
            }
            Assert.Equal("fresh-csrf", request.Headers.GetValues("X-CSRF-TOKEN").Single());
            Assert.Equal(refreshed ? "rotated+xsrf" : "saved+xsrf", request.Headers.GetValues("X-XSRF-TOKEN").Single());
            return AfAuditSupport.Json(new { });
        }, "session=fake; XSRF-TOKEN=saved%2Bxsrf", new Dictionary<string, string> { ["X-CSRF-TOKEN"] = "stale", ["X-XSRF-TOKEN"] = "stale" });
        using GetterBase getter = host == "litgorod.ru" ? new LitgorodGetter(config) : new LitmarketGetter(config);
        await getter.Init();
        using var response = await config.Client.PostAsync("https://" + host + "/reader", new StringContent("{}"));
    }

    [Theory]
    [InlineData("https://readli.net/book/")]
    [InlineData("https://readli.net/chitat-online/?b=123")]
    public async Task ReadliBrowserSessionKeepsDomainForCardChaptersAndCover(string input)
    {
        var paths = new List<string>();
        using var config = Create("readli.net", request =>
        {
            Assert.Equal("readli.net", request.RequestUri!.Host);
            Assert.Null(request.Headers.Host);
            Assert.Contains("session=fake", request.Headers.GetValues("Cookie").Single());
            paths.Add(request.RequestUri.PathAndQuery);
            if (request.RequestUri.AbsolutePath == "/cover.jpg")
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([255, 216, 255, 224]) };
                response.Content.Headers.ContentType = new("image/jpeg");
                return response;
            }
            var html = request.RequestUri.PathAndQuery switch
            {
                "/chitat-online/?b=123" => "<h1><a href='/book/'>Книга</a></h1>",
                "/chitat-online/?b=123&pg=1" => "<div class='reading__text'><h3>Глава</h3><p>Полный текст.</p></div>",
                _ => "<span class='button-pages__right'>1 страница</span><div class='book-image'><a href='/chitat-online/?b=123'>Читать</a><img src='/cover.jpg'></div><h1 class='main-info__title'>Книга</h1><a class='main-info__link' href='/author'>Автор</a>"
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html) };
        });
        using var getter = new ReadliGetter(config);
        await getter.Init();
        await getter.AuthorizeBrowserSession();
        using var book = await getter.Get(new Uri(input));
        Assert.Contains("Полный текст", Assert.Single(book.Chapters).Content);
        Assert.NotNull(book.Cover);
        Assert.Contains("/cover.jpg", paths);
        Assert.Contains("/chitat-online/?b=123&pg=1", paths);
    }

    internal static BookGetterConfig Create(string host, Func<HttpRequestMessage, HttpResponseMessage> responder,
        string cookies = "session=fake", IReadOnlyDictionary<string, string> headers = null, Options options = null)
    {
        options ??= new Options();
        options.SiteSession = new SiteAuthSession(BrowserSiteSession.Kind,
            new BrowserSiteSession { SiteOrigin = "https://" + host, Scopes = [new() { Origin = "https://" + host, Cookie = cookies, Headers = headers ?? new Dictionary<string, string>() }] }.Serialize(), host);
        var config = AfAuditSupport.Config(new AfAuditSupport.Handler(_ => throw new InvalidOperationException("Клиент будет заменён")), options);
        // Реальный runtime state Config: setter адаптера и HTTP-handler работают с одной jar,
        // а не с двумя независимыми снимками, как при отдельном тесте handler.
        config.GetBrowserCookie(new Uri("https://" + host), "session");
        var state = typeof(BookGetterConfig).GetField("_browserSessionState", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(config)!;
        var handler = (BrowserSessionHandler)Activator.CreateInstance(typeof(BrowserSessionHandler), BindingFlags.Instance | BindingFlags.NonPublic,
            null, [state], null)!;
        handler.InnerHandler = new AfAuditSupport.Handler(responder);
        config.Client.Dispose();
        typeof(BookGetterConfig).GetProperty(nameof(BookGetterConfig.Client))!.SetValue(config, new HttpClient(handler));
        return config;
    }

    private static string EncryptForAuthorToday(string html, string userId)
    {
        var secret = $"yek:{userId}:FjPg]{{2+$8JRvv~(:rmy8LDkVZR+pSXopxUte7hFbA6I=";
        using var aes = Aes.Create();
        aes.Key = Encoding.UTF8.GetBytes(Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(secret))))[..16];
        aes.IV = aes.Key;
        return Convert.ToBase64String(aes.EncryptCbc(Encoding.UTF8.GetBytes(html), aes.IV));
    }
}
