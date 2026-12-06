using System.Net;
using System.Security.Authentication;
using Elib2Ebook.DomainServices.Extensions;

namespace Elib2Ebook.DomainServices.Tests.Configs;

public sealed class HttpTlsRetryTests
{
    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    [InlineData("SEND")]
    public async Task NestedCertificateAuthenticationFailureIsNotRetried(string mode)
    {
        var original = new HttpRequestException("TLS failed",
            new AuthenticationException("Certificate name mismatch"));
        var handler = new Handler(_ => throw original);
        using var client = new HttpClient(handler);

        var actual = await Assert.ThrowsAsync<HttpRequestException>(() => SendAsync(client, mode));

        Assert.Same(original, actual);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    [InlineData("SEND")]
    public async Task AuthenticationFailureInsideAnIoWrapperIsNotRetried(string mode)
    {
        var original = new HttpRequestException("TLS failed",
            new IOException("Transport wrapper", new AuthenticationException("Certificate rejected")));
        var handler = new Handler(_ => throw original);
        using var client = new HttpClient(handler);

        var actual = await Assert.ThrowsAsync<HttpRequestException>(() => SendAsync(client, mode));

        Assert.Same(original, actual);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    [InlineData("SEND")]
    public async Task TransientIoFailureStillRetries(string mode)
    {
        var handler = new Handler(call => call == 1
            ? throw new HttpRequestException("Connection interrupted", new IOException("Temporary I/O failure"))
            : new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(handler);

        using var response = await SendAsync(client, mode);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    [InlineData("SEND")]
    public async Task CancellationIsNotRetried(string mode)
    {
        var handler = new Handler(_ => throw new OperationCanceledException());
        using var client = new HttpClient(handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SendAsync(client, mode));

        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task CallerCancellationStopsBeforeRetryingTransientFailure()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new Handler(_ =>
        {
            cancellation.Cancel();
            throw new HttpRequestException("Interrupted", new IOException("Temporary I/O failure"));
        });
        using var client = new HttpClient(handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendWithTriesAsync(
            () => new(HttpMethod.Get, "https://example.org/book"),
            TimeSpan.FromMilliseconds(1), cancellation.Token));

        Assert.Equal(1, handler.Calls);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string mode)
    {
        var uri = new Uri("https://example.org/book");
        var pause = TimeSpan.FromMilliseconds(1);
        using var content = new StringContent("synthetic");
        return mode switch
        {
            "GET" => await client.GetWithTriesAsync(uri, pause),
            "POST" => await client.PostWithTriesAsync(uri, content, pause),
            _ => await client.SendWithTriesAsync(() => new(HttpMethod.Get, uri), pause)
        };
    }

    private sealed class Handler(Func<int, HttpResponseMessage> response) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(response(++Calls));
    }
}
