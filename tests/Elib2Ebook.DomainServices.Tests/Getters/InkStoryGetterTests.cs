using System.Net;
using System.Text;
using System.Text.Json;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.RanobeOvh.Getters;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public class InkStoryGetterTests
{
    private const string BookId = "00000000-0000-0000-0000-000000000001";
    private const string MainBranch = "00000000-0000-0000-0000-000000000002";
    private const string OtherBranch = "00000000-0000-0000-0000-000000000003";
    private static string Id(int n) => $"10000000-0000-0000-0000-{n:D12}";
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/ScLttAAAAABJRU5ErkJggg==");
    private const string ReaderKey = "synthetic-public-reader-key";

    [Theory]
    [InlineData("https://inkstory.net/content/test", true)]
    [InlineData("https://manga.ovh/content/test", true)]
    [InlineData("https://www.inkstory.net/content/test", true)]
    [InlineData("https://inkstory.net.evil.test/content/test", false)]
    [InlineData("https://inkstory.net:444/content/test", false)]
    [InlineData("https://user@inkstory.net/content/test", false)]
    public void RecognizesOnlyCurrentAndLegacyPublicHosts(string url, bool accepted)
    {
        using var getter = Create([]);
        Assert.Equal(accepted, getter.IsSameUrl(new Uri(url)));
    }

    [Fact]
    public async Task LegacyLinkDownloadsOneCompleteBranchInReadingOrderAndAllPagesAreRequired()
    {
        var requests = new List<string>();
        using var getter = Create(requests, new Options { NoImage = true });
        using var book = await getter.Get(new Uri("https://manga.ovh/content/test"));
        Assert.Equal("https://inkstory.net/content/test", book.Url.AbsoluteUri);
        Assert.Equal("Проверочная манга", book.Title);
        Assert.Equal("Автор", book.Author.Name);
        Assert.Equal(new[] { "Глава 1", "Глава 2", "Глава 3" }, book.Chapters.Select(chapter => chapter.Title));
        Assert.All(book.Chapters, chapter => Assert.Equal(2, chapter.Images.Count()));
        Assert.DoesNotContain(requests, url => url.Contains(Id(4)));
        Assert.Equal(6, requests.Count(url => url.StartsWith("https://static.inuko.me/")));
        Assert.All(book.Chapters.SelectMany(chapter => chapter.Images), image => Assert.Equal(Png, image.Content));
        Assert.Equal(new[] { "0.png", "1.png", "0.png", "1.png", "0.png", "1.png" },
            requests.Where(url => url.StartsWith("https://static.inuko.me/")).Select(url => new Uri(url).Segments.Last()));
    }

    [Fact]
    public async Task SelectedRangeAndLimitAreAppliedBeforeDownloadingChapterPages()
    {
        var requests = new List<string>();
        var handler = Handler(requests);
        using var config = AfAuditSupport.Config(handler, new Options { Start = 2, End = 3 });
        var count = 0;
        config.ValidateSelectedChapterCount = value => count = value;
        using var getter = new MangaOvhGetter(config);
        using var book = await getter.Get(new Uri("https://inkstory.net/content/test"));
        Assert.Equal(2, count);
        Assert.Equal(new[] { "Глава 2", "Глава 3" }, book.Chapters.Select(chapter => chapter.Title));
        Assert.DoesNotContain(requests, url => url.EndsWith(Id(1)));
    }

    [Fact]
    public async Task PreviewDoesNotDownloadChaptersAndMetadataIsReused()
    {
        var requests = new List<string>();
        var options = new Options { NoChapters = true };
        using var getter = Create(requests, options);
        using var preview = await getter.Get(new Uri("https://inkstory.net/content/test"));
        Assert.Empty(preview.Chapters);
        Assert.Single(requests);
        options.NoChapters = false;
        using var book = await getter.Get(new Uri("https://inkstory.net/content/test"));
        Assert.Equal(1, requests.Count(url => url.EndsWith("/chapters")));
        Assert.Equal(3, book.Chapters.Count());
    }

    [Theory]
    [InlineData("toc-missing")]
    [InlineData("toc-duplicate")]
    [InlineData("toc-script")]
    [InlineData("toc-unresolved")]
    [InlineData("toc-truncated")]
    [InlineData("toc-nonobject")]
    [InlineData("toc-expansion")]
    public async Task InvalidOrExecutableTocNeverStartsChapterDownload(string fault)
    {
        var requests = new List<string>();
        using var getter = Create(requests, fault: fault);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri("https://inkstory.net/content/test")));
        Assert.Contains("Неполная книга", error.Message);
        Assert.Equal(2, requests.Count);
    }

    [Theory]
    [InlineData("pages-empty")]
    [InlineData("pages-gap")]
    [InlineData("pages-duplicate")]
    [InlineData("wrong-book")]
    [InlineData("wrong-branch")]
    [InlineData("wrong-chapter")]
    [InlineData("corrupted")]
    [InlineData("invalid-image")]
    public async Task IncompleteOrWrongChapterIsNotReturnedAsSuccess(string fault)
    {
        var requests = new List<string>();
        using var getter = Create(requests, fault: fault);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri("https://inkstory.net/content/test")));
        Assert.Contains("Неполная книга", error.Message);
    }

    [Fact]
    public async Task MissingRequiredImageFailsEvenWithNoImageSetting()
    {
        using var getter = Create([], new Options { NoImage = true }, "image-denied");
        await Assert.ThrowsAsync<HttpRequestException>(() => getter.Get(new Uri("https://inkstory.net/content/test")));
    }

    [Fact]
    public async Task EncodedPublicPagesAreDecodedAcrossBufferBoundariesBeforeReturningBook()
    {
        using var getter = Create([], new Options { Start = 1, End = 1 }, "encoded-pages");
        using var book = await getter.Get(new Uri("https://inkstory.net/content/test"));
        Assert.All(Assert.Single(book.Chapters).Images, image => Assert.Equal(LargePng(), image.Content));
    }

    [Theory]
    [InlineData("wrong-reader-key")]
    [InlineData("missing-reader-key")]
    [InlineData("damaged-page")]
    public async Task UnreadableEncodedPagesFailInsteadOfProducingDamagedCbz(string fault)
    {
        using var getter = Create([], new Options { Start = 1, End = 1 }, fault);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri("https://inkstory.net/content/test")));
        Assert.Contains("Неполная книга", error.Message);
    }

    private static byte[] LargePng() => Png.Concat(Enumerable.Range(0, 150000).Select(i => (byte)(i % 251))).ToArray();
    private static byte[] Encoded(byte[] bytes)
    {
        var key = Encoding.UTF8.GetBytes(ReaderKey);
        return bytes.Select((b, i) => (byte)(b ^ key[i % key.Length])).ToArray();
    }

    private static MangaOvhGetter Create(List<string> requests, Options options = null, string fault = null)
        => new(AfAuditSupport.Config(Handler(requests, fault), options));

    private static AfAuditSupport.Handler Handler(List<string> requests, string fault = null) => new(request =>
    {
        var url = request.RequestUri!;
        requests.Add(url.AbsoluteUri);
        if (url.Host == "static.inuko.me")
        {
            Assert.Equal("https://inkstory.net/", request.Headers.Referrer?.AbsoluteUri);
            if (fault == "image-denied") return new HttpResponseMessage(HttpStatusCode.Forbidden);
            var encoded = fault is "encoded-pages" or "wrong-reader-key" or "missing-reader-key";
            var bytes = fault == "damaged-page" ? new byte[32] : encoded ? Encoded(LargePng()) : Png;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            response.Content.Headers.ContentType = new(encoded ? "application/octet-stream" : "image/png");
            return response;
        }
        Assert.Equal("inkstory.net", url.Host);
        var body = url.AbsolutePath.EndsWith("/chapters") ? Toc(fault) : url.AbsolutePath == "/content/test" ? Card() : Chapter(url.Segments.Last(), fault);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
    });

    private static string Card()
    {
        var metadata = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["@type"] = "ComicSeries", ["url"] = "https://inkstory.net/content/test", ["name"] = "Проверочная манга",
            ["author"] = new[] { new { name = "Автор" } }
        });
        return "<script type='application/ld+json'>" + metadata + "</script>";
    }

    private static string Toc(string fault)
    {
        var branches = JsonSerializer.Serialize(new[]
        {
            new { id = OtherBranch, bookId = BookId, chaptersCount = 1, deleted = false },
            new { id = MainBranch, bookId = BookId, chaptersCount = fault == "toc-missing" ? 4 : 3, deleted = false }
        });
        var toc = JsonSerializer.Serialize(new[] { 3, 4, 2, 1 }.Select(n => new
        {
            id = fault == "toc-duplicate" && n == 1 ? Id(2) : Id(n), bookId = BookId, branchId = n == 4 ? OtherBranch : MainBranch,
            number = n, volume = 1, title = $"Глава {n}", name = "Скобки ], { и текст chapters:$R[90]=[] внутри строки"
        }));
        if (fault == "toc-script") toc = "[globalThis.execute()]";
        if (fault == "toc-unresolved") toc = "[$R[999]]";
        if (fault == "toc-truncated") toc = "[{id:";
        if (fault == "toc-nonobject") toc = "[null]";
        if (fault == "toc-expansion") toc = "[$R[3]=[1]," + string.Join(",", Enumerable.Range(4, 20).Select(n => $"$R[{n}]=[$R[{n - 1}],$R[{n - 1}]]")) + "]";
        return Ssr("branches:$R[1]=" + branches + ",chapters:$R[2]=" + toc);
    }

    private static string Chapter(string id, string fault)
    {
        var pageIndexes = fault == "pages-empty" ? Array.Empty<int>() : fault == "pages-gap" ? [0, 2] : fault == "pages-duplicate" ? [0, 0] : new[] { 1, 0 };
        var data = new
        {
            id = fault == "wrong-chapter" ? Id(99) : id,
            bookId = fault == "wrong-book" ? Id(99) : BookId,
            branchId = fault == "wrong-branch" ? OtherBranch : MainBranch,
            corrupted = fault == "corrupted",
            pages = pageIndexes.Select(index => new { index, image = fault == "invalid-image" ? "javascript:alert(1)" : $"https://static.inuko.me/{id}/{index}.png" })
        };
        var json = JsonSerializer.Serialize(data).Replace("{\"id\":", "{id:")
            .Replace("\"pages\":", "pages:$R[11]=").Replace("\"corrupted\":false", "corrupted:!1");
        // В настоящей странице сначала встречается краткая запись этой главы в оглавлении.
        var key = fault == "missing-reader-key" ? "" : "decryptionKey:" + JsonSerializer.Serialize(fault == "wrong-reader-key" ? "incorrect-key" : ReaderKey) + ",";
        return Ssr(key + "chapters:$R[5]=[$R[6]={id:" + JsonSerializer.Serialize(id) + "}],chapter:$R[10]=" + json);
    }

    private static string Ssr(string data) => "<script id='$tsr-stream-barrier'>$_TSR.router=($R=>$R[0]={" + data + "})($R[\"tsr\"]);</script>";
}
