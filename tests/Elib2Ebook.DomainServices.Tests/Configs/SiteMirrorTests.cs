using System.Net;
using Elib2Ebook.DomainServices.Configs;

namespace Elib2Ebook.DomainServices.Tests.Configs;

public class SiteMirrorTests
{
    private static readonly Uri Site = new("https://books.example");
    private static readonly Uri Mirror = new("https://mirror.example");

    [Fact]
    public void RegistryRecognizesInactiveDirectLinksAndKeepsSelectedSnapshot()
    {
        var registry = new SiteMirrorRegistry();
        registry.ReplaceBindings([new("one", Site.AbsoluteUri, Mirror.AbsoluteUri, true)]);
        var frozen = registry.Resolve(new Uri(Site, "/comicbooks/123?chapter=7#page"));
        registry.ReplaceBindings([new("two", Site.AbsoluteUri, "https://second.example", true, true)]);
        Assert.False(frozen.TrustCredentials);
        Assert.Equal("https://mirror.example/comicbooks/123?chapter=7#page", frozen.Rewrite(new Uri(Site, "/comicbooks/123?chapter=7#page")).AbsoluteUri);
        registry.ReplaceBindings([new("one", Site.AbsoluteUri, Mirror.AbsoluteUri)]);
        Assert.Null(registry.Resolve(Site));
        Assert.NotNull(registry.Resolve(new Uri(Mirror, "/book/1")));
        Assert.Equal("https://books.example/book/1", registry.Canonicalize(new Uri(Mirror, "/book/1")).AbsoluteUri);
        Assert.Equal(new Uri("https://mirror.example.attacker/book/1"), registry.Canonicalize(new Uri("https://mirror.example.attacker/book/1")));
    }

    [Fact]
    public void OnlyExactCanonicalOriginRoutesAndPunycodeIsEquivalent()
    {
        var route = new SiteMirrorRoute(Site, Site, Mirror, false);
        foreach (var uri in new[] { "http://books.example/book", "https://books.example:8443/book", "https://api.books.example/book", "https://cdn.example/book", "https://books.example.attacker/book" })
            Assert.Equal(new Uri(uri), route.Rewrite(new Uri(uri)));
        var unicode = new Uri("https://книги.рф");
        Assert.True(SiteMirrorRoute.SameOrigin(unicode, new Uri("https://" + unicode.IdnHost)));
    }

    [Fact]
    public void RegistryRejectsAmbiguousAndUnsafeMappingsAtomically()
    {
        var registry = new SiteMirrorRegistry();
        registry.ReplaceBindings([new("one", Site.AbsoluteUri, Mirror.AbsoluteUri, true)]);
        Assert.Throws<ArgumentException>(() => registry.ReplaceBindings([new("one", Site.AbsoluteUri, Mirror.AbsoluteUri, true), new("two", Site.AbsoluteUri, "https://second.example", true)]));
        Assert.Throws<ArgumentException>(() => registry.ReplaceBindings([new("one", Site.AbsoluteUri, Mirror.AbsoluteUri), new("two", "https://elsewhere.example", Mirror.AbsoluteUri)]));
        Assert.Throws<ArgumentException>(() => registry.ReplaceBindings([new("one", Site.AbsoluteUri, "http://mirror.example")]));
        Assert.Throws<ArgumentException>(() => registry.ReplaceBindings([new("one", Site.AbsoluteUri, "https://user:secret@mirror.example")]));
        Assert.Single(registry.Bindings);
        Assert.Equal(Mirror, registry.Resolve(Site).MirrorOrigin);
    }

    [Fact]
    public async Task AnonymousMirrorDropsAllNonTransportHeadersIncludingUnknownCredentials()
    {
        using var client = Client(false, request =>
        {
            Assert.Equal(new Uri(Mirror, "/book/123?q=hello"), request.RequestUri);
            Assert.Single(request.Headers);
            Assert.True(request.Headers.Contains("Accept"));
            return Ok();
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Site, "/book/123?q=hello"));
        foreach (var header in new[] { "Authorization", "Cookie", "X-Secret-New-Header", "Referer", "Host", "Session-Id", "auth-token" })
            request.Headers.TryAddWithoutValidation(header, "private-test-value");
        request.Headers.TryAddWithoutValidation("Accept", "text/html");
        using var response = await client.SendAsync(request);
    }

    [Theory]
    [InlineData("POST", "https://books.example/login", true)]
    [InlineData("GET", "https://books.example/book?%74oken=private", false)]
    [InlineData("GET", "https://mirror.example/book?access_token=private", false)]
    [InlineData("GET", "https://books.example/book", true)]
    public async Task AnonymousMirrorRejectsCredentialBodiesAndQueriesBeforeTransport(string method, string url, bool body)
    {
        var calls = 0;
        using var client = Client(false, _ => { calls++; return Ok(); });
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (body) request.Content = new StringContent("private-test-value");
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendAsync(request));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ExplicitTrustAllowsLoginOnlyOnSelectedOriginAndRewritesReferer()
    {
        using var client = Client(true, request =>
        {
            Assert.Equal(new Uri(Mirror, "/login"), request.RequestUri);
            Assert.Equal(new Uri(Mirror, "/book/1"), request.Headers.Referrer);
            Assert.True(request.Headers.Contains("Authorization"));
            Assert.NotNull(request.Content);
            Assert.Null(request.Headers.Host);
            return Ok();
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Site, "/login")) { Content = new StringContent("test-login") };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer test");
        request.Headers.Host = Site.Host;
        request.Headers.Referrer = new Uri(Site, "/book/1");
        using var response = await client.SendAsync(request);
    }

    [Fact]
    public async Task ApiRequestsRetainTheirOwnOriginAndHeaders()
    {
        using var client = Client(false, request =>
        {
            Assert.Equal("api.books.example", request.RequestUri.Host);
            Assert.True(request.Headers.Contains("Authorization"));
            return Ok();
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.books.example/info");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer test");
        using var response = await client.SendAsync(request);
    }

    [Fact]
    public async Task ProbeObservesOnlyResponsesFromActualMirror()
    {
        var observed = 0;
        using var client = new HttpClient(new MirrorRoutingHandler(new(Site, Site, Mirror, false),
            onMirrorResponse: _ => observed++) { InnerHandler = new Handler(_ => Ok()) });
        using var a = await client.GetAsync("https://api.books.example/metadata");
        Assert.Equal(0, observed);
        using var b = await client.GetAsync(new Uri(Site, "/book/1"));
        Assert.Equal(1, observed);
    }

    [Fact]
    public async Task MirrorRedirectToAnotherDomainCannotCarryTrustedHeadersOrLoginBody()
    {
        var calls = new List<Uri>();
        var transport = new Handler(request =>
        {
            calls.Add(request.RequestUri);
            if (request.RequestUri.Host == Mirror.Host)
                return new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) { Headers = { Location = new Uri("https://outside.example/target") } };
            Assert.Empty(request.Headers);
            return Ok();
        });
        var router = new MirrorRoutingHandler(new(Site, Site, Mirror, true)) { InnerHandler = transport };
        using var client = new HttpClient(new RequestPolicyHandler(new RequestPacer(new Options { DelayMode = 0 }, new SiteRequestPolicy()), null, router));
        using var get = new HttpRequestMessage(HttpMethod.Get, new Uri(Site, "/book"));
        get.Headers.TryAddWithoutValidation("Session-Id", "private-test-value");
        using var first = await client.SendAsync(get);
        Assert.Equal(2, calls.Count);
        using var post = new HttpRequestMessage(HttpMethod.Post, new Uri(Site, "/login")) { Content = new StringContent("private-test-value") };
        using var second = await client.SendAsync(post);
        Assert.Equal(HttpStatusCode.TemporaryRedirect, second.StatusCode);
        Assert.Equal(3, calls.Count);
    }

    private static HttpClient Client(bool trusted, Func<HttpRequestMessage, HttpResponseMessage> response)
        => new(new MirrorRoutingHandler(new(Site, Site, Mirror, trusted)) { InnerHandler = new Handler(response) });
    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK) { Content = new StringContent("ok") };
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(response(request));
    }
}
