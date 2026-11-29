using System.Net;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.BooksYandex;
using Elib2Ebook.ExternalServices.BooksYandex.Getters;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class BooksYandexBrowserSessionTests
{
    private const string Cookies = "Session_id=private-session; yandexuid=private-uid";

    [Fact]
    public async Task ProfileValidationUsesConfirmedBffContractAndReturnsName()
    {
        var handler = new AfAuditSupport.Handler(request =>
        {
            Assert.Equal(BooksYandexSession.ProfileEndpoint, request.RequestUri.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(Cookies, Assert.Single(request.Headers.GetValues("Cookie")));
            Assert.Equal("true", Assert.Single(request.Headers.GetValues("Apollo-Require-Preflight")));
            Assert.DoesNotContain(Cookies, request.RequestUri.AbsoluteUri);
            return AfAuditSupport.Json(new { data = new { userMeta = new { authenticated = true }, userProfile = new { id = "42", name = "Читатель", login = "reader" } } });
        });
        using var client = new HttpClient(handler);
        var profile = await BooksYandexSession.ValidateProfileAsync(client, Cookies);
        Assert.Equal("Читатель", profile.Name);
        Assert.Equal("42", profile.Id);
        Assert.Equal(1, handler.Calls);
        Assert.False(client.DefaultRequestHeaders.Contains("Cookie"));
    }

    [Fact]
    public async Task LegacyManualTokenIsOnlyAttachedToApiAndNeverToAudioCdn()
    {
        var handler = new AfAuditSupport.Handler(request =>
        {
            if (request.RequestUri.Host == "api.bookmate.ru")
            {
                Assert.Equal("private-token", Assert.Single(request.Headers.GetValues("auth-token")));
                return request.RequestUri.AbsolutePath.EndsWith("playlists.json")
                    ? AfAuditSupport.Json(new { tracks = new[] { new { offline = new { max_bit_rate = new { url = "https://audio.example/full.m4a" } } } } })
                    : AfAuditSupport.Json(new { audiobook = new { uuid = "book", title = "Книга" } });
            }
            Assert.Equal("audio.example", request.RequestUri.Host);
            Assert.False(request.Headers.Contains("auth-token"));
            Assert.False(request.Headers.Contains("Cookie"));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0, 0, 0, 24, 102, 116, 121, 112, 77, 52, 65, 32, 0, 0, 0, 0]) };
        });
        using var config = AfAuditSupport.Config(handler, new Options { Login = "private-token" });
        using var getter = new BooksYandexBooksGetter(config);
        await getter.Authorize();
        using var book = await getter.Get(new Uri("https://books.yandex.ru/audiobooks/book"));
        Assert.Single(book.AudioTracks);
        Assert.Equal(3, handler.Calls);
        Assert.False(config.Client.DefaultRequestHeaders.Contains("auth-token"));
    }

    [Theory]
    // Первый ответ действительно получен без входа 29.11.2026 через официальный BFF.
    [InlineData("{\"data\":{\"userMeta\":{\"authenticated\":false},\"userProfile\":null}}")]
    [InlineData("{\"error\":{\"code\":401,\"message\":\"private-server-error\"}}")]
    [InlineData("{\"data\":{\"userMeta\":{\"authenticated\":true},\"userProfile\":{\"name\":\"reader\"}}}")]
    [InlineData("{\"errors\":[{\"message\":\"private-server-error\"}],\"data\":{\"userMeta\":{\"authenticated\":true},\"userProfile\":{\"id\":42}}}")]
    [InlineData("<html>private-server-error</html>")]
    public async Task Http200WithoutConfirmedIdentityIsNeverAcceptedOrLeaked(string json)
    {
        var handler = new AfAuditSupport.Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => BooksYandexSession.ValidateAsync(client, Cookies));
        Assert.DoesNotContain("private", error.ToString());
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    public async Task RejectedProfileDoesNotRetryOrFallBack(int code)
    {
        var handler = new AfAuditSupport.Handler(_ => new HttpResponseMessage((HttpStatusCode)code));
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => BooksYandexSession.ValidateAsync(client, Cookies));
        Assert.Equal((HttpStatusCode)code, error.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("token")]
    [InlineData("Session_id=x\r\nHost: attacker.test")]
    public async Task InvalidCookieInputDoesNotMakeRequest(string cookies)
    {
        var handler = new AfAuditSupport.Handler(_ => throw new InvalidOperationException("Запрос не ожидается"));
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidOperationException>(() => BooksYandexSession.ValidateAsync(client, cookies));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("https://books.yandex.ru/audiobooks/krestnyy-otets-v5XzsmJe?utm_place=post_slider")]
    [InlineData("https://books.yandex.ru/audiobooks/v5XzsmJe")]
    public async Task BrowserSessionUsesCookieProxyAndCanonicalIdButNeverSendsCookiesToCover(string url)
    {
        var paths = new List<string>();
        var handler = new AfAuditSupport.Handler(request =>
        {
            paths.Add(request.RequestUri.AbsolutePath);
            if (request.RequestUri.Host == "books.yandex.ru")
            {
                Assert.Equal("/node-api/p/api/v5/audiobooks/v5XzsmJe", request.RequestUri.AbsolutePath);
                Assert.Equal(Cookies, Assert.Single(request.Headers.GetValues("Cookie")));
                Assert.False(request.Headers.Contains("auth-token"));
                return AfAuditSupport.Json(new { audiobook = new { uuid = "v5XzsmJe", title = "Аудиокнига", cover = new { large = "https://covers.example/cover.png" } } });
            }
            Assert.Equal("covers.example", request.RequestUri.Host);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.False(request.Headers.Contains("auth-token"));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([137, 80, 78, 71, 13, 10, 26, 10]) };
        });
        using var config = AfAuditSupport.Config(handler, new Options { NoChapters = true, SiteSession = new SiteAuthSession(BooksYandexSession.Kind, Cookies, "books.yandex.ru") });
        using var getter = new BooksYandexBooksGetter(config);
        await getter.Authorize();
        using var book = await getter.Get(new Uri(url));
        Assert.Equal(BookContentKind.Audio, book.ContentKind);
        Assert.Equal("/audiobooks/v5XzsmJe", book.Url.AbsolutePath);
        Assert.Equal(2, paths.Count);
        Assert.False(config.Client.DefaultRequestHeaders.Contains("Cookie"));
    }
}
