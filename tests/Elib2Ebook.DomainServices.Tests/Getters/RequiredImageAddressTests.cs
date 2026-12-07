using System.Net;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class RequiredImageAddressTests
{
    [Theory]
    [InlineData("<img>")]
    [InlineData("<img src=''>")]
    [InlineData("<img src=' ' data-src=' '>")]
    [InlineData("<img src='http://[invalid'>")]
    [InlineData("<img src='file:///private/page.png'>")]
    public async Task ComicCannotSilentlyDropAPageWithMissingOrInvalidAddress(string broken)
    {
        using var config = AfAuditSupport.Config(new PngHandler(), new Options { Format = ["cbz"] });
        using var getter = new ImageGetter(config);

        await Assert.ThrowsAnyAsync<Exception>(() => getter.Images("<img src='/first.png'>" + broken));
    }

    [Theory]
    [InlineData("<img>")]
    [InlineData("<img src=''>")]
    [InlineData("<img src='http://[invalid'>")]
    [InlineData("<img src='file:///private/page.png'>")]
    public async Task OptionalTextIllustrationCanStillBeRemoved(string broken)
    {
        using var config = AfAuditSupport.Config(new PngHandler(), new Options { Format = ["fb2"] });
        using var getter = new ImageGetter(config);

        var (html, images) = await getter.Images("<p>Текст остаётся.</p><img src='/first.png'>" + broken);

        Assert.Single(images);
        Assert.Contains("Текст остаётся.", html);
        Assert.Equal(1, html.Split("<img", StringSplitOptions.None).Length - 1);
    }

    [Theory]
    [InlineData("cbz", "<img src='' data-src='/second.png'>")]
    [InlineData("cbz", "<img src=' ' data-src='../second.png'>")]
    [InlineData("fb2", "<img src='' data-src='/second.png'>")]
    [InlineData("cbz", "<img src='/second.png'>")]
    public async Task RelativeAndLazyImageAddressesKeepEveryPage(string format, string second)
    {
        using var config = AfAuditSupport.Config(new PngHandler(), new Options { Format = [format] });
        using var getter = new ImageGetter(config);

        var (_, images) = await getter.Images("<img src='/first.png'>" + second);

        Assert.Equal(2, images.Length);
        Assert.All(images, image => Assert.True(File.Exists(image.FilePath)));
    }

    private sealed class ImageGetter(BookGetterConfig config) : GetterBase(config)
    {
        protected override Uri SystemUrl => new("https://mangalib.me/");
        public override Task<Book> Get(Uri url) => throw new NotSupportedException();
        internal async Task<(string Html, TempFile[] Images)> Images(string html)
        {
            var document = html.AsHtmlDoc();
            var images = (await GetImages(document, new Uri("https://mangalib.me/chapter/"))).ToArray();
            return (document.DocumentNode.InnerHtml, images);
        }
    }

    private sealed class PngHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("https", request.RequestUri!.Scheme);
            Assert.Equal("mangalib.me", request.RequestUri.Host);
            Assert.True(request.RequestUri.AbsolutePath is "/first.png" or "/second.png");
            var content = new ByteArrayContent([137, 80, 78, 71, 13, 10, 26, 10]);
            content.Headers.ContentType = new("image/png");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = content });
        }
    }
}
