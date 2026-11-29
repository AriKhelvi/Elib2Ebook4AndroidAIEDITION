using System.Net;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Http;

namespace Elib2Ebook.DomainServices.Tests.Configs;

public sealed class BrowserSessionCookiePathTests
{
    [Fact]
    public async Task RemovingNarrowCookieRestoresRootCookieWithoutResurrectingLoaderValues()
    {
        const string origin = "https://cookie-path.example";
        var snapshot = new BrowserSiteSession
        {
            SiteOrigin = origin,
            Scopes = [new() { Origin = origin, Cookie = "sid=captured-root" }]
        };
        var loaderCookies = new CookieContainer();
        loaderCookies.Add(new Uri(origin), new Cookie("sid", "old-loader-root", "/"));
        loaderCookies.Add(new Uri(origin), new Cookie("sid", "old-loader-narrow", "/private"));
        loaderCookies.Add(new Uri(origin), new Cookie("mature", "1", "/"));
        var calls = 0;
        using var client = new HttpClient(new BrowserSessionHandler(snapshot, loaderCookies)
        {
            InnerHandler = new Handler(request =>
            {
                var cookies = request.Headers.GetValues("Cookie").Single().Split("; ");
                Assert.Contains("mature=1", cookies);
                Assert.DoesNotContain(cookies, cookie => cookie.Contains("old-loader", StringComparison.Ordinal));
                var sameName = cookies.Where(cookie => cookie.StartsWith("sid=", StringComparison.Ordinal)).ToArray();
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                switch (++calls)
                {
                    case 1:
                        Assert.Equal(["sid=captured-root"], sameName);
                        response.Headers.TryAddWithoutValidation("Set-Cookie", "sid=current-private; Path=/private; Secure");
                        break;
                    case 2:
                        Assert.Equal(["sid=current-private", "sid=captured-root"], sameName);
                        response.Headers.TryAddWithoutValidation("Set-Cookie", "sid=; Max-Age=0; Path=/private; Secure");
                        break;
                    case 3:
                        Assert.Equal(["sid=captured-root"], sameName);
                        break;
                    default: Assert.Fail("Лишний сетевой запрос."); break;
                }
                return response;
            })
        });

        using (await client.GetAsync(origin + "/private/login-complete")) { }
        using (await client.GetAsync(origin + "/private/read")) { }
        using (await client.GetAsync(origin + "/private/read")) { }

        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task ExpiredBrowserCookieNeverFallsBackToOldLoaderAccount()
    {
        const string origin = "https://cookie-expiry.example";
        var snapshot = new BrowserSiteSession
        {
            SiteOrigin = origin, Scopes = [new() { Origin = origin, Cookie = "sid=current-account" }]
        };
        var loaderCookies = new CookieContainer();
        loaderCookies.Add(new Uri(origin), new Cookie("sid", "previous-account", "/"));
        loaderCookies.Add(new Uri(origin), new Cookie("rotating", "previous-token", "/"));
        loaderCookies.Add(new Uri(origin), new Cookie("mature", "1", "/"));
        var calls = 0;
        using var client = new HttpClient(new BrowserSessionHandler(snapshot, loaderCookies)
        {
            InnerHandler = new Handler(request =>
            {
                var cookies = request.Headers.GetValues("Cookie").Single();
                Assert.Contains("mature=1", cookies);
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                switch (++calls)
                {
                    case 1:
                        Assert.Contains("sid=current-account", cookies);
                        Assert.DoesNotContain("previous-account", cookies);
                        response.Headers.TryAddWithoutValidation("Set-Cookie", "rotating=current-token; Path=/; Secure");
                        break;
                    case 2:
                        Assert.Contains("rotating=current-token", cookies);
                        Assert.DoesNotContain("previous-token", cookies);
                        response.Headers.TryAddWithoutValidation("Set-Cookie", new[]
                        { "sid=; Max-Age=0; Path=/; Secure", "rotating=; Max-Age=0; Path=/; Secure" });
                        break;
                    case 3:
                        Assert.Equal("mature=1", cookies);
                        break;
                    default: Assert.Fail("Лишний сетевой запрос."); break;
                }
                return response;
            })
        });
        for (var index = 0; index < 3; index++)
            using (await client.GetAsync(origin + "/book")) { }
        Assert.Equal(3, calls);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(send(request));
    }
}
