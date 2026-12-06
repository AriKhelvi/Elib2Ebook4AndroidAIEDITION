using System.Net;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.StrokiMts;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class StrokiMtsSessionTests
{
    [Fact]
    public async Task PrivateProfileUsesExistingIosContractAndExactLowercaseHeaders()
    {
        using var client = new HttpClient(new AfAuditSupport.Handler(request =>
        {
            Assert.Equal("https://stroki.mts.ru/api/clients/profiles", request.RequestUri.AbsoluteUri);
            Assert.Equal("ios", request.Headers.GetValues("platform").Single());
            Assert.Equal("5.0", request.Headers.GetValues("api-version").Single());
            Assert.Equal("5.53", request.Headers.GetValues("app-version").Single());
            Assert.Equal("test-token", request.Headers.GetValues("access-token").Single());
            Assert.All(request.Headers, header => Assert.Equal(header.Key.ToLowerInvariant(), header.Key));
            Assert.True(Guid.TryParse(request.Headers.GetValues("install-guid").Single(), out _));
            Assert.Matches("^[a-f0-9]{32}$", request.Headers.GetValues("signature").Single());
            Assert.False(request.Headers.Contains("Cookie"));
            return AfAuditSupport.Json(new { data = new { avatar = (string)null }, error = (object)null });
        }));
        await StrokiMtsSession.ValidateAsync(client, "test-token");
        Assert.False(client.DefaultRequestHeaders.Contains("access-token"));
    }

    [Theory]
    [InlineData(400, "{\"error\":{\"message\":\"private-token Incorrect HEADERS\"}}")]
    [InlineData(401, "private-token")]
    [InlineData(403, "{\"error\":{\"message\":\"private-token Access-token is invalid\"}}")]
    [InlineData(302, "")]
    [InlineData(200, "{\"data\":{\"title\":\"Public book\"}}")]
    [InlineData(200, "{\"data\":{\"avatar\":null},\"error\":{\"message\":\"private-token\"}}")]
    [InlineData(200, "{\"data\":{}}")]
    [InlineData(200, "<html>private-token</html>")]
    public async Task ErrorCardOrMalformedResponseDoesNotConfirmLogin(int status, string body)
    {
        var handler = new AfAuditSupport.Handler(_ => new((HttpStatusCode)status) { Content = new StringContent(body) });
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StrokiMtsSession.ValidateAsync(client, "test-token"));
        Assert.DoesNotContain("private-token", error.ToString());
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("private-token\r\nCookie: secret")]
    [InlineData("token with spaces")]
    public async Task InvalidTokenDoesNotMakeARequest(string token)
    {
        var handler = new AfAuditSupport.Handler(_ => throw new InvalidOperationException("Сеть не ожидалась"));
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidOperationException>(() => StrokiMtsSession.ValidateAsync(client, token));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("https://cdn.stroki.mts.ru/api/files")]
    [InlineData("https://stroki.mts.ru.evil.example/api/files")]
    [InlineData("http://stroki.mts.ru/api/files")]
    [InlineData("https://stroki.mts.ru:444/api/files")]
    [InlineData("https://reader@stroki.mts.ru/api/files")]
    [InlineData("https://stroki.mts.ru/book/test-1")]
    public void TokenCannotBeAttachedOutsideExactApiOrigin(string url)
        => Assert.Throws<InvalidOperationException>(() => StrokiMtsSession.CreateApiRequest(new(url), "test-token", "5.53", "5.0"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BrowserOrManualTokenReachesApiButNeverTheDownloadedFile(bool browserSession)
    {
        var fileDownloaded = false;
        var handler = new AfAuditSupport.Handler(request =>
        {
            if (request.RequestUri.Host == "files.example")
            {
                fileDownloaded = true;
                Assert.False(request.Headers.Contains("access-token"));
                Assert.False(request.Headers.Contains("Cookie"));
                return new(HttpStatusCode.OK) { Content = new StringContent("sample pdf") };
            }
            Assert.Equal("test-token", request.Headers.GetValues("access-token").Single());
            return new(HttpStatusCode.OK) { Content = new StringContent(request.RequestUri.AbsolutePath switch
            {
                "/api/books/multi/1" => "{\"data\":{\"items\":[{\"textBook\":{\"id\":1,\"title\":\"Книга\",\"imageUrl\":{},\"authors\":[],\"contentInfo\":{\"fileType\":\"PDF\"}}}]}}",
                "/api/books/files" => "{\"data\":{\"full\":[{\"fileId\":1}]}}",
                "/api/books/files/data/link/1" => "{\"data\":{\"url\":\"https://files.example/book.pdf\"}}",
                _ => throw new InvalidOperationException("Неожиданный маршрут")
            }) };
        });
        var options = new Options { NoImage = true, Login = browserSession ? null : "test-token",
            SiteSession = browserSession ? new(StrokiMtsSession.Kind, "test-token", "stroki.mts.ru") : null };
        using var config = AfAuditSupport.Config(handler, options);
        using var getter = new StrokiMtsGetter(config);
        await getter.Authorize();
        Assert.False(config.Client.DefaultRequestHeaders.Contains("access-token"));
        using var book = await getter.Get(new Uri("https://stroki.mts.ru/book/test-1"));
        Assert.True(fileDownloaded);
    }

    [Fact]
    public async Task ForeignAccountIsRejectedBeforeNetwork()
    {
        var handler = new AfAuditSupport.Handler(_ => throw new InvalidOperationException("Сеть не ожидалась"));
        using var config = AfAuditSupport.Config(handler, new Options
            { SiteSession = new(StrokiMtsSession.Kind, "test-token", "other.example") });
        using var getter = new StrokiMtsGetter(config);
        await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Authorize());
        Assert.Equal(0, handler.Calls);
    }
}
