using System.Net;
using System.Net.Http.Headers;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Http;

namespace Elib2Ebook.DomainServices.Tests.Configs;

public sealed class LitnetReaderHeaderScopeTests
{
    [Theory]
    [InlineData("https://superapi.litnet.com/v2/chapters/1/content", true)]
    [InlineData("https://sapi.litnet.com/v1/book/contents", false)]
    [InlineData("https://litnet.com/book/1", false)]
    [InlineData("https://cdn.example/image.jpg", false)]
    [InlineData("https://superapi.litnet.com.evil.test/v2/chapters/1/content", false)]
    [InlineData("https://superapi.litnet.com:8443/v2/chapters/1/content", false)]
    [InlineData("http://superapi.litnet.com/v2/chapters/1/content", false)]
    public async Task ReaderBearerRemainsOnlyOnExactHttpsApiOrigin(string destination, bool expected)
    {
        var options = new Options { LitnetSessionProvider = (_, _) => Task.FromResult(new BrowserAuthSession("private", "device")) };
        using var client = new HttpClient(new CredentialHeaderScopeHandler(options)
        {
            InnerHandler = new Capture(request => Assert.Equal(expected, request.Headers.Authorization != null))
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "private");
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
