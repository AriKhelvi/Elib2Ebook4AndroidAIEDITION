using System.Net;
using Elib2Ebook.DomainServices.Extensions;

namespace Elib2Ebook.DomainServices.Tests.Extensions;

public sealed class HttpSuccessResponseTests
{
    public static TheoryData<string, int> Cases
    {
        get
        {
            var data = new TheoryData<string, int>();
            foreach (var method in new[] { "get", "post", "send" })
                foreach (var status in new[] { 200, 201, 202, 204, 206 }) data.Add(method, status);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task SuccessfulResponseIsReturnedWithoutRepeatingRequest(string method, int status)
    {
        using var handler = new SuccessHandler((HttpStatusCode)status);
        using var client = new HttpClient(handler);
        using var content = new StringContent("synthetic request");
        var url = new Uri("https://example.test/resource");
        var delay = TimeSpan.FromMilliseconds(1);

        using var response = method switch
        {
            "get" => await client.GetWithTriesAsync(url, delay),
            "post" => await client.PostWithTriesAsync(url, content, delay),
            _ => await client.SendWithTriesAsync(() => new(HttpMethod.Get, url), delay)
        };

        Assert.Equal(1, handler.Requests);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal("synthetic response", await response.Content.ReadAsStringAsync());
    }

    private sealed class SuccessHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                RequestMessage = request, Content = new StringContent("synthetic response")
            });
        }
    }
}
