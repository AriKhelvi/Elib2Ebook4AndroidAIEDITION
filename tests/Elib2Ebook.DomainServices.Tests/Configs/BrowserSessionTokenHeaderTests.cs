using System.Net;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Http;
using Elib2Ebook.DomainServices.Misc;

namespace Elib2Ebook.DomainServices.Tests.Configs;

public sealed class BrowserSessionTokenHeaderTests
{
    [Theory]
    [InlineData("https://api.reader.example/book", true)]
    [InlineData("https://reader.example/book", false)]
    [InlineData("https://images.reader.example/book", false)]
    [InlineData("https://api.reader.example:444/book", false)]
    [InlineData("http://api.reader.example/book", false)]
    public async Task TokenHeaderIsReplayedOnlyToItsObservedExactHttpsOrigin(string destination, bool expected)
    {
        var snapshot = new BrowserSiteSession
        {
            SiteOrigin = "https://reader.example",
            Scopes = [new() { Origin = "https://reader.example" }, new()
            {
                Origin = "https://api.reader.example",
                Headers = new Dictionary<string, string> { ["Token"] = "observed-private-token" }
            }]
        };
        var options = new Options { SiteSession = new(BrowserSiteSession.Kind, snapshot.Serialize(), "reader.example") };
        using var client = new HttpClient(new BrowserSessionHandler(snapshot)
        {
            InnerHandler = new CredentialHeaderScopeHandler(options)
            {
                InnerHandler = new Handler(request =>
                {
                    Assert.Equal(expected, request.Headers.Contains("Token"));
                    if (expected) Assert.Equal("observed-private-token", request.Headers.GetValues("Token").Single());
                    return new(HttpStatusCode.OK);
                })
            }
        });
        client.DefaultRequestHeaders.TryAddWithoutValidation("Token", "stale-token");
        using var response = await client.GetAsync(destination);
    }

    [Fact]
    public void TokenHeaderAndItsFoldedContinuationAreFullyRedacted()
    {
        var cleaned = LogText.Clean("Token: first-private-token, second-private-token\r\n\tfolded-private-token");
        Assert.DoesNotContain("private-token", cleaned);
        Assert.Contains(LogText.Hidden, cleaned);
        var lines = LogText.CleanLines(["Token: first-private-token, second-private-token", "\tfolded-private-token", "HTTP status=200"]).ToArray();
        Assert.DoesNotContain("private-token", string.Join('\n', lines));
        Assert.Equal("HTTP status=200", lines[^1]);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(send(request));
    }
}
