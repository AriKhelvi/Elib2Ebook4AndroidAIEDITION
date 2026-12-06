using System.Net;
using System.Text.Json;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.Boosty;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class BoostySessionTests
{
    private static string CookieValue => Uri.EscapeDataString(JsonSerializer.Serialize(new
        { accessToken = "test-access-token", refreshToken = "test-refresh-token", expiresAt = 9999999999999L }));

    [Fact]
    public async Task ValidatesExactProfileEndpointAndReturnsStableIdentity()
    {
        using var client = new HttpClient(new AfAuditSupport.Handler(request =>
        {
            Assert.Equal("https://api.boosty.to/v1/user/current", request.RequestUri.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization.Scheme);
            Assert.Equal("test-access-token", request.Headers.Authorization.Parameter);
            Assert.DoesNotContain("token", request.RequestUri.Query);
            return AfAuditSupport.Json(new { id = 42, name = "Тестовый автор" });
        }));
        var session = await BoostySession.ValidateAsync(client, CookieValue);
        Assert.Equal("42", session.Subject);
        Assert.Equal("Тестовый автор", session.DisplayName);
        Assert.Null(client.DefaultRequestHeaders.Authorization);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(200)]
    public async Task TokenPresenceOrArbitrarySuccessfulJsonDoesNotProveLogin(int status)
    {
        using var client = new HttpClient(new AfAuditSupport.Handler(_ =>
            AfAuditSupport.Json(new { error = "private-test-token" }, (HttpStatusCode)status)));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => BoostySession.ValidateAsync(client, CookieValue));
        Assert.DoesNotContain("private-test", error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{broken}")]
    [InlineData("%257B%2522accessToken%2522%253A%2522private%2522%257D")]
    [InlineData("%7B%22accessToken%22%3A%22bad%5Cr%5Cntoken%22%7D")]
    public async Task InvalidCookieIsRejectedBeforeAnyRequest(string cookie)
    {
        var handler = new AfAuditSupport.Handler(_ => throw new InvalidOperationException("Сеть не ожидалась"));
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidOperationException>(() => BoostySession.ValidateAsync(client, cookie));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task GetterScopesCookieToHtmlOriginAndBearerToApiRequestsOnly()
    {
        var handler = new AfAuditSupport.Handler(request =>
        {
            if (request.RequestUri.Host == "api.boosty.to")
            {
                Assert.Equal("test-access-token", request.Headers.Authorization?.Parameter);
                if (request.RequestUri.AbsolutePath == "/v1/user/current") return AfAuditSupport.Json(new { id = 42, name = "Тест" });
                return AfAuditSupport.Json(new { data = Array.Empty<object>(), extra = new { isLast = true } });
            }
            Assert.Null(request.Headers.Authorization);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<h1>Тест</h1>") };
        });
        using var config = AfAuditSupport.Config(handler, new Options { SiteSession = new("boosty-cookie", CookieValue, "boosty.to") });
        using var getter = new BoostyGetter(config);
        await getter.Authorize();
        Assert.NotNull(config.CookieContainer.GetCookies(new Uri("https://boosty.to/test"))["auth"]);
        Assert.Empty(config.CookieContainer.GetCookies(new Uri("https://api.boosty.to/")));
        Assert.Empty(config.CookieContainer.GetCookies(new Uri("https://images.boosty.to/")));
        Assert.Empty(config.CookieContainer.GetCookies(new Uri("https://boosty.to.attacker/")));
        Assert.Null(config.Client.DefaultRequestHeaders.Authorization);
        using var blog = await getter.Get(new Uri("https://boosty.to/test"));
        Assert.Empty(blog.Chapters);
    }

    [Fact]
    public async Task ForeignSessionIsRejectedBeforeNetwork()
    {
        var handler = new AfAuditSupport.Handler(_ => throw new InvalidOperationException("Сеть не ожидалась"));
        using var getter = new BoostyGetter(AfAuditSupport.Config(handler,
            new Options { SiteSession = new("boosty-cookie", CookieValue, "other.example") }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Authorize());
        Assert.Equal(0, handler.Calls);
    }
}
