using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Elib2Ebook.DomainServices.Extensions;

namespace Elib2Ebook.DomainServices.Tests.Configs;

public sealed class HttpRetryAfterTests
{
    [Theory]
    [InlineData("GET", false)]
    [InlineData("POST", false)]
    [InlineData("SEND", false)]
    [InlineData("GET", true)]
    [InlineData("POST", true)]
    [InlineData("SEND", true)]
    public async Task ServiceUnavailableWaitsForServerMinimumAfterResponse(string mode, bool dateHeader)
    {
        var firstResponse = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        if (dateHeader)
        {
            // Серверные часы могут отличаться от часов телефона.
            firstResponse.Headers.Date = DateTimeOffset.UtcNow.AddMinutes(5);
            firstResponse.Headers.RetryAfter = new(firstResponse.Headers.Date.Value.AddSeconds(1));
        }
        else firstResponse.Headers.RetryAfter = new(TimeSpan.FromSeconds(1));
        var timer = new Stopwatch();
        var handler = new Handler(call =>
        {
            if (call == 1) { timer.Start(); return firstResponse; }
            Assert.True(timer.Elapsed >= TimeSpan.FromMilliseconds(950), $"Повтор отправлен через {timer.ElapsedMilliseconds} мс");
            return new(HttpStatusCode.OK);
        });
        using var client = new HttpClient(handler);
        using var response = await SendAsync(client, mode, TimeSpan.FromMilliseconds(1));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    [InlineData("SEND")]
    public async Task LongerCallerPauseIsNotShortenedByRetryAfter(string mode)
    {
        var timer = new Stopwatch();
        var handler = new Handler(call =>
        {
            if (call == 1)
            {
                timer.Start();
                var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                response.Headers.RetryAfter = new(TimeSpan.Zero);
                return response;
            }
            Assert.True(timer.Elapsed >= TimeSpan.FromMilliseconds(190));
            return new(HttpStatusCode.OK);
        });
        using var client = new HttpClient(handler);
        using var response = await SendAsync(client, mode, TimeSpan.FromMilliseconds(200));
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData("GET", false)]
    [InlineData("POST", false)]
    [InlineData("SEND", false)]
    [InlineData("GET", true)]
    [InlineData("POST", true)]
    [InlineData("SEND", true)]
    public async Task ExcessiveServerPauseStopsRetriesInsteadOfSendingEarly(string mode, bool infiniteClientTimeout)
    {
        var handler = new Handler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter = new(TimeSpan.FromMinutes(10));
            return response;
        });
        using var client = new HttpClient(handler)
            { Timeout = infiniteClientTimeout ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(100) };
        using var response = await SendAsync(client, mode, TimeSpan.FromMilliseconds(1)).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("GET", "invalid")]
    [InlineData("POST", "invalid")]
    [InlineData("SEND", "invalid")]
    [InlineData("GET", "past")]
    [InlineData("POST", "past")]
    [InlineData("SEND", "past")]
    public async Task PastOrInvalidRetryAfterUsesOrdinaryPause(string mode, string header)
    {
        var handler = new Handler(call =>
        {
            var response = new HttpResponseMessage(call == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
            if (header == "past") response.Headers.RetryAfter = new(DateTimeOffset.UtcNow.AddDays(-1));
            else response.Headers.TryAddWithoutValidation("Retry-After", "not-a-delay");
            return response;
        });
        using var client = new HttpClient(handler);
        using var response = await SendAsync(client, mode, TimeSpan.FromMilliseconds(1)).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData("GET", 403)]
    [InlineData("POST", 403)]
    [InlineData("SEND", 403)]
    [InlineData("GET", 429)]
    [InlineData("POST", 429)]
    [InlineData("SEND", 429)]
    public async Task AccessAndRateLimitsAreNeverRetried(string mode, int status)
    {
        var handler = new Handler(_ =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)status);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(1));
            return response;
        });
        using var client = new HttpClient(handler);
        using var response = await SendAsync(client, mode, TimeSpan.FromMilliseconds(1));
        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task CancellableSendStopsDuringServerPauseWithoutAnotherRequest()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new Handler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(5));
            cancellation.CancelAfter(100);
            return response;
        });
        using var client = new HttpClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendWithTriesAsync(
            () => new(HttpMethod.Get, "https://example.org/book"), TimeSpan.FromMilliseconds(1), cancellation.Token));
        Assert.Equal(1, handler.Calls);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string mode, TimeSpan pause)
    {
        var uri = new Uri("https://example.org/book");
        using var content = new StringContent("test");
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
