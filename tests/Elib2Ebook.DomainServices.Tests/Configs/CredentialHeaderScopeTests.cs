using System.Net;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Http;

namespace Elib2Ebook.DomainServices.Tests.Configs;

public sealed class CredentialHeaderScopeTests
{
    [Theory]
    [InlineData("https://api.bookmate.ru/api/v5/books/x", "auth-token")]
    [InlineData("https://api.litres.ru/foundation/api/users/me/detailed", "Session-Id")]
    [InlineData("https://stroki.mts.ru/api/books/multi/1", "access-token")]
    [InlineData("https://stroki.mts.ru/api/clients/profiles", "access-token")]
    [InlineData("https://stroki.mts.ru/book/test-1", null)]
    [InlineData("https://stroki.mts.ru/api-lookalike/file", null)]
    [InlineData("https://stroki.mts.ru/api/../file", null)]
    [InlineData("https://stroki.mts.ru:444/api/books/multi/1", null)]
    [InlineData("https://api.cdnlibs.org/api/manga/1", "Authorization")]
    [InlineData("https://cdn.example/image.jpg", null)]
    [InlineData("https://api.litres.ru.evil.example/file", null)]
    [InlineData("http://api.litres.ru/file", null)]
    [InlineData("https://api.litres.ru:444/file", null)]
    public async Task DefaultApiHeadersAreScopedToExactHttpsOrigin(string destination, string expected)
    {
        using var client = new HttpClient(new CredentialHeaderScopeHandler(new Options { Url = ["https://ranobelib.me/book/1"] })
            { InnerHandler = new Capture(request =>
            {
                var present = request.Headers.Where(header => header.Key != "Accept").Select(header => header.Key).ToArray();
                Assert.Equal(expected == null ? [] : new[] { expected }, present);
                Assert.True(request.Headers.Contains("Accept"));
            }) });
        foreach (var name in new[] { "auth-token", "Session-Id", "access-token", "Authorization" })
            client.DefaultRequestHeaders.TryAddWithoutValidation(name, "private-token");
        client.DefaultRequestHeaders.Add("Accept", "image/*");
        using var response = await client.GetAsync(destination);
    }

    [Theory]
    [InlineData("https://books.yandex.ru/node-api/p/a/4/user", true)]
    [InlineData("https://books.yandex.ru/node-api/bff-graphql-api/", true)]
    [InlineData("https://books.yandex.ru/node-api/p-evil/", false)]
    [InlineData("https://books.yandex.ru/books/1", false)]
    [InlineData("https://api.bookmate.ru/a/4/user", false)]
    [InlineData("https://cdn.example/audio.mp3", false)]
    public async Task YandexCookiesAreRestrictedToConfirmedProxyPaths(string destination, bool expected)
    {
        using var client = new HttpClient(new CredentialHeaderScopeHandler(new Options
            { SiteSession = new("yandex-cookie", "Session_id=private", "books.yandex.ru") })
            { InnerHandler = new Capture(request => Assert.Equal(expected, request.Headers.Contains("Cookie"))) });
        client.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", "Session_id=private");
        using var response = await client.GetAsync(destination);
    }

    [Theory]
    [InlineData("v2.slashlib.me", "v2.slashlib.me", "https://hapi.hentaicdn.org/api/manga/1", true)]
    [InlineData("v2.slashlib.me", null, "https://hapi.hentaicdn.org/api/auth/oauth/token", true)]
    [InlineData("v2.slashlib.me", "v2.slashlib.me", "https://api.cdnlibs.org/api/manga/1", false)]
    [InlineData("mangalib.me", "mangalib.me", "https://hapi.hentaicdn.org/api/manga/1", false)]
    [InlineData("mangalib.org", "mangalib.me", "https://api.cdnlibs.org/api/manga/1", true)]
    [InlineData("v2.slashlib.me", "mangalib.me", "https://hapi.hentaicdn.org/api/manga/1", false)]
    [InlineData("v2.slashlib.me", "mangalib.me", "https://api.cdnlibs.org/api/manga/1", false)]
    [InlineData("v2.slashlib.me", "v2.shlib.life", "https://hapi.hentaicdn.org/api/manga/1", false)]
    [InlineData("v2.slashlib.me", "v2.slashlib.me", "https://img3.hentaicdn.org/page.png", false)]
    [InlineData("v2.slashlib.me", "v2.slashlib.me", "https://v2.shlib.life/api/manga/1", false)]
    [InlineData("v2.slashlib.me", "v2.slashlib.me", "https://hapi.hentaicdn.org.attacker.example/api/manga/1", false)]
    [InlineData("v2.slashlib.me", "v2.slashlib.me", "https://hapi.hentaicdn.org:444/api/manga/1", false)]
    [InlineData("v2.slashlib.me", "v2.slashlib.me", "http://hapi.hentaicdn.org/api/manga/1", false)]
    [InlineData("v2.slashlib.me", "v2.slashlib.me", "https://user@hapi.hentaicdn.org/api/manga/1", false)]
    [InlineData("v2.slashlib.me", "v2.slashlib.me", "https://hapi.hentaicdn.org/api-lookalike/file", false)]
    public async Task LibSocialBearerIsScopedToSelectedSiteRatherThanSharedAcrossBothApis(
        string bookHost, string sessionHost, string destination, bool expected)
    {
        var options = new Options
        {
            Url = [$"https://{bookHost}/ru/manga/1--test"],
            SiteSession = sessionHost == null ? null : new("libsocial", "private-token", sessionHost)
        };
        using var client = new HttpClient(new CredentialHeaderScopeHandler(options)
        {
            InnerHandler = new Capture(request => Assert.Equal(expected, request.Headers.Authorization != null))
        });
        client.DefaultRequestHeaders.Authorization = new("Bearer", "private-token");
        using var response = await client.GetAsync(destination);
    }

    private sealed class Capture(Action<HttpRequestMessage> inspect) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            inspect(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
