using System.Net;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.AuthorToday;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public class AuthorTodayImageRequestTests
{
    [Theory]
    [InlineData("author.today", false)]
    [InlineData("cm.author.today", false)]
    [InlineData("author.today", true)]
    [InlineData("cm.author.today", true)]
    public async Task ResizedImageKeepsQueryAndOriginalHostWhenTransportAddressChanges(string host, bool bypass)
    {
        using var getter = new Probe(AfAuditSupport.Config(new AfAuditSupport.Handler(_ =>
            new HttpResponseMessage(bypass ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK))));
        await getter.Init();
        var image = new Uri($"https://{host}/content/2026/cover.jpg?width=265&height=400&rmode=max&type=webp");

        using var request = getter.ImageRequest(image);

        Assert.Equal(image.PathAndQuery, request.RequestUri!.PathAndQuery);
        Assert.Equal(bypass ? "185.26.98.195" : "author.today", request.RequestUri.Host);
        Assert.Equal(host, request.Headers.Host);
    }

    [Fact]
    public void ExternalImageKeepsItsOwnOriginAndQuery()
    {
        using var getter = new Probe(AfAuditSupport.Config(new AfAuditSupport.Handler(_ => throw new Exception("Сеть не требуется"))));
        var image = new Uri("https://images.example.test/photo.png?width=300");
        using var request = getter.ImageRequest(image);
        Assert.Equal(image, request.RequestUri);
        Assert.Null(request.Headers.Host);
    }

    private sealed class Probe(BookGetterConfig config) : AuthorTodayGetter(config)
    {
        public HttpRequestMessage ImageRequest(Uri uri) => GetImageRequestMessage(uri);
    }
}
