using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using Elib2Ebook.DomainServices.Builders;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Misc;
using Elib2Ebook.ExternalServices.MyBook;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public class MyBookBrowserSessionTests
{
    private static readonly Uri BookUrl = new("https://mybook.ru/author/test/book/");
    private const string Prefix = "/storage/public/books/server-issued-private-directory/";
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a52kAAAAASUVORK5CYII=");

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BrowserCookieDownloadsServerSelectedBookAndPreservesSections(bool preview, bool noImage)
    {
        var requested = new List<string>();
        using var config = Create(request =>
        {
            requested.Add(request.RequestUri!.AbsolutePath);
            Assert.Contains("session=own-browser-session", request.Headers.GetValues("Cookie").Single());
            Assert.Null(request.Headers.Authorization); // Подпись одной XHR не воспроизводится для других URL.
            return Response(request, Reader(preview), Manifest);
        }, new Options { NoImage = noImage });
        using var getter = new MyBookGetter(config);
        await getter.Init();
        await getter.AuthorizeBrowserSession();

        using var book = await getter.Get(BookUrl);

        Assert.Equal("Проверочная книга", book.Title);
        var chapters = book.Chapters.ToArray();
        Assert.Equal(new[] { "Глава 1", "Глава 2" }, chapters.Select(chapter => chapter.Title));
        Assert.Contains("Первый текст", chapters[0].Content);
        Assert.Contains("Второй текст", chapters[1].Content);
        Assert.Equal(noImage ? 0 : 1, chapters.Sum(chapter => chapter.Images.Count()));
        Assert.Equal(!noImage, requested.Contains(Prefix + "EPUB/image.png"));
        Assert.DoesNotContain(requested, path => path.Contains("mobile-download") || path.StartsWith("/api/auth"));
        Assert.DoesNotContain(Prefix + "EPUB/style.css", requested);
        Assert.Empty(Directory.GetFiles(config.TempFolder.Path, "*.epub"));
        var warnings = ((AfAuditSupport.AuditLogger)config.Logger).Warnings;
        if (preview) Assert.Contains(warnings, warning => warning.Contains("только ознакомительный фрагмент"));
        else Assert.DoesNotContain(warnings, warning => warning.Contains("ознакомительный фрагмент"));
    }

    [Theory]
    [InlineData("{\"id\":43,\"is_preview\":false,\"prefix\":\"/storage/book/\"}")]
    [InlineData("{\"id\":42,\"prefix\":\"/storage/book/\"}")]
    [InlineData("{\"id\":42,\"is_preview\":false,\"prefix\":\"https://foreign.example/private/\"}")]
    [InlineData("{\"id\":42,\"is_preview\":false,\"prefix\":\"http://mybook.ru/private/\"}")]
    [InlineData("{\"id\":42,\"is_preview\":false,\"prefix\":\"/\"}")]
    [InlineData("{\"id\":42,\"is_preview\":false,\"prefix\":\"/storage/book/?token=private\"}")]
    public async Task InvalidReaderContractStopsBeforeAnyStorageRequest(string settings)
    {
        var requested = new List<string>();
        using var config = Create(request =>
        {
            requested.Add(request.RequestUri!.AbsolutePath);
            return Response(request, "<script>window.readerArgs=" + settings + ";</script>", Manifest);
        });
        using var getter = new MyBookGetter(config);
        await getter.Init();
        await getter.AuthorizeBrowserSession();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(BookUrl));

        Assert.Contains("браузерной читалке", error.Message);
        Assert.Equal(2, requested.Count);
        Assert.All(requested, path => Assert.StartsWith("/author/test/book", path));
        Assert.Empty(Directory.GetFiles(config.TempFolder.Path, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("https://foreign.example/stolen.xhtml")]
    [InlineData("../../../outside.xhtml")]
    [InlineData("%2e%2e/%2e%2e/outside.xhtml")]
    public async Task ManifestCannotSendOwnSessionOrReadOutsideServerPrefix(string path)
    {
        var manifest = Manifest.Replace("one.xhtml", path);
        var requested = new List<string>();
        using var config = Create(request =>
        {
            requested.Add(request.RequestUri!.AbsolutePath);
            return Response(request, Reader(false), manifest);
        });
        using var getter = new MyBookGetter(config);
        await getter.Init();
        await getter.AuthorizeBrowserSession();

        await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(BookUrl));

        Assert.Equal(4, requested.Count);
        Assert.Empty(Directory.GetFiles(config.TempFolder.Path, "*.epub"));
    }

    [Fact]
    public async Task UnsupportedSpineMediaIsAnErrorInsteadOfEmptyBook()
    {
        var requested = new List<string>();
        using var config = Create(request =>
        {
            requested.Add(request.RequestUri!.AbsolutePath);
            return Response(request, Reader(false), Manifest.Replace("media-type='application/xhtml+xml'", "media-type='application/pdf'"));
        });
        using var getter = new MyBookGetter(config);
        await getter.Init();
        await getter.AuthorizeBrowserSession();

        await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(BookUrl));

        Assert.Equal(4, requested.Count);
        Assert.Empty(Directory.GetFiles(config.TempFolder.Path, "*.epub"));
    }

    [Fact]
    public async Task ForbiddenChapterDoesNotProduceSuccessOrKeepPartialEpub()
    {
        using var config = Create(request => request.RequestUri!.AbsolutePath.EndsWith("two.xhtml")
            ? new(HttpStatusCode.Forbidden) { Content = new StringContent("Access denied") }
            : Response(request, Reader(false), Manifest));
        using var getter = new MyBookGetter(config);
        await getter.Init();
        await getter.AuthorizeBrowserSession();

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => getter.Get(BookUrl));

        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.Empty(Directory.GetFiles(config.TempFolder.Path, "*.epub"));
        Assert.DoesNotContain("server-issued-private-directory", error.ToString());
    }

    [Fact]
    public async Task CancellationDuringManifestTransferDeletesPartialEpub()
    {
        using var cancellation = new CancellationTokenSource();
        using var config = Create(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("one.xhtml")) cancellation.Cancel();
            return Response(request, Reader(false), Manifest);
        });
        config.CancellationToken = cancellation.Token;
        using var getter = new MyBookGetter(config);
        await getter.Init();
        await getter.AuthorizeBrowserSession();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => getter.Get(BookUrl));

        Assert.Empty(Directory.GetFiles(config.TempFolder.Path, "*.epub"));
    }

    [Fact]
    public async Task MetadataOnlyDoesNotFetchReaderAndDiagnosticsHidePrivateDirectory()
    {
        var requested = new List<string>();
        using var config = Create(request =>
        {
            requested.Add(request.RequestUri!.AbsolutePath);
            return Response(request, Reader(false), Manifest);
        }, new Options { NoChapters = true });
        using var getter = new MyBookGetter(config);
        await getter.Init();
        await getter.AuthorizeBrowserSession();

        using var book = await getter.Get(BookUrl);

        Assert.Single(requested);
        Assert.Empty(book.Chapters);
        var safe = DownloadDiagnostics.SafeUri(new Uri("https://mybook.ru" + Prefix + "EPUB/one.xhtml"));
        Assert.DoesNotContain("server-issued-private-directory", safe);
        Assert.DoesNotContain("one.xhtml", safe);
    }

    [Theory]
    [InlineData(1, 1, null, 1)]
    [InlineData(2, null, null, 2)]
    [InlineData(null, null, "Глава 2", 2)]
    public async Task ImportedEpubRespectsExplicitChapterRange(int? start, int? end, string name, int position)
    {
        var options = new Options { Start = start, End = end, StartName = name, EndName = name };
        using var config = Create(request => Response(request, Reader(false), Manifest), options);
        using var getter = new MyBookGetter(config);
        await getter.Init();
        await getter.AuthorizeBrowserSession();

        using var book = await getter.Get(BookUrl);

        var chapter = Assert.Single(book.Chapters);
        Assert.Equal($"Глава {position}", chapter.Title);
        Assert.Equal(position, options.SelectedChapterRange.First);
        Assert.Equal(position, options.SelectedChapterRange.Last);
        Assert.Equal(position == 1 ? 1 : 0, chapter.Images.Count());
    }

    [Theory]
    [InlineData(3, null)]
    [InlineData(2, 1)]
    [InlineData(0, 1)]
    public async Task MissingEpubRangeNeverReturnsTheWholeBook(int start, int? end)
    {
        using var config = Create(request => Response(request, Reader(false), Manifest), new Options { Start = start, End = end });
        using var getter = new MyBookGetter(config);
        await getter.Init();
        await getter.AuthorizeBrowserSession();
        await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(BookUrl));
    }

    [Fact]
    public async Task SelectionRejectsAReferenceThatWouldLoseItsNote()
    {
        using var config = Create(request => request.RequestUri!.AbsolutePath switch
        {
            Prefix + "EPUB/one.xhtml" => Html("<html><body><p>Текст<a role='doc-noteref' href='two.xhtml#note'>[1]</a></p></body></html>"),
            Prefix + "EPUB/two.xhtml" => Html("<html><body><p>Другая глава</p><span id='note'></span><p>Сноска без границ</p></body></html>"),
            _ => Response(request, Reader(false), Manifest)
        }, new Options { End = 1 });
        using var getter = new MyBookGetter(config);
        await getter.Init();
        await getter.AuthorizeBrowserSession();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(BookUrl));
        Assert.Contains("сноску", error.Message);
    }

    [Fact]
    public async Task SelectionKeepsReferencedIllustratedNoteButNotOtherChapterOrItsReturnLink()
    {
        using var config = Create(request => request.RequestUri!.AbsolutePath switch
        {
            Prefix + "EPUB/one.xhtml" => Html("<html xmlns='http://www.w3.org/1999/xhtml'><body><h1>Глава 1</h1>" +
                "<p>Текст <a class='footnote' href='two.xhtml#note'>[1]</a> и <a href='two.xhtml#other'>подпись</a></p></body></html>"),
            Prefix + "EPUB/two.xhtml" => Html("<html xmlns='http://www.w3.org/1999/xhtml'><body><h1>Глава 2</h1>" +
                "<p id='other'>Исключённая глава <a class='footnote' href='#note'>[1]</a></p>" +
                "<div id='note' class='footnote-content'><p>Нужное примечание</p><img src='image.png'/></div>" +
                "<div id='unused' class='footnote-content'><p>Постороннее примечание</p></div></body></html>"),
            _ => Response(request, Reader(false), Manifest)
        }, new Options { Start = 1, End = 1 });
        using var getter = new MyBookGetter(config);
        await getter.Init();
        await getter.AuthorizeBrowserSession();
        using var book = await getter.Get(BookUrl);

        var chapter = Assert.Single(book.Chapters);
        Assert.Single(chapter.Images);
        Assert.Contains("подпись", chapter.Content);
        Assert.DoesNotContain("Исключённая глава", chapter.Content);
        Assert.DoesNotContain("Постороннее примечание", chapter.Content);
        var output = new Options { SavePath = config.TempFolder.Path, BookNamePattern = "slice" };
        await new EpubBuilder(output, config.Logger).Build(book);
        using var zip = ZipFile.OpenRead(Path.Combine(output.SavePath, "slice.epub"));
        var page = Assert.Single(zip.Entries, entry => entry.FullName.EndsWith("chapter-1.html"));
        using var stream = page.Open();
        var doc = XDocument.Load(stream);
        Assert.Contains("Нужное примечание", doc.Root!.Value);
        var links = doc.Descendants().Where(node => node.Name.LocalName == "a" && node.Attribute("href") != null).ToList();
        Assert.Single(links, node => (string)node.Attribute("role") == "doc-noteref");
        Assert.Single(links, node => (string)node.Attribute("role") == "doc-backlink");
        foreach (var link in links)
            Assert.Single(doc.Descendants(), node => (string)node.Attribute("id") == link.Attribute("href")!.Value.TrimStart('#'));
    }

    private static BookGetterConfig Create(Func<HttpRequestMessage, HttpResponseMessage> responder, Options options = null)
    {
        options ??= new Options();
        options.Timeout = 30;
        return BrowserSessionAdapterTests.Create("mybook.ru", responder, "session=own-browser-session",
            new Dictionary<string, string> { ["Authorization"] = "OAuth oauth_signature=not-reusable" }, options);
    }

    private static string Reader(bool preview) => "<script>window.readerArgs="
        + JsonSerializer.Serialize(new { id = 42, prefix = Prefix, is_preview = preview }) + ";window.ready=true;</script>";

    private static HttpResponseMessage Response(HttpRequestMessage request, string reader, string manifest)
    {
        Assert.Equal("mybook.ru", request.RequestUri!.Host);
        var path = request.RequestUri.AbsolutePath;
        if (path.TrimEnd('/') == "/author/test/book")
        {
            var json = JsonSerializer.Serialize(new { props = new { initialProps = new { pageProps = new { book = new {
                id = 42, name = "Проверочная книга", type = "text", annotation = "Описание", bookfile = "/mobile-download/book.epub",
                authors = new[] { new { cover_name = "Автор", absolute_url = "/author/test/" } }, mapfiles = Array.Empty<object>(), bookfiles = Array.Empty<object>()
            } } } } });
            return Html("<script id='__NEXT_DATA__'>" + json + "</script>");
        }
        if (path == "/author/test/book/reader/") return Html(reader);
        return path switch
        {
            Prefix + "META-INF/container.xml" => Html("<container version='1.0' xmlns='urn:oasis:names:tc:opendocument:xmlns:container'><rootfiles><rootfile full-path='EPUB/book.opf' media-type='application/oebps-package+xml'/></rootfiles></container>"),
            Prefix + "EPUB/book.opf" => Html(manifest),
            Prefix + "EPUB/toc.ncx" => Html("<ncx xmlns='http://www.daisy.org/z3986/2005/ncx/' version='2005-1'><head><meta name='dtb:uid' content='test'/></head><docTitle><text>Проверочная книга</text></docTitle><navMap><navPoint id='one' playOrder='1'><navLabel><text>Глава 1</text></navLabel><content src='one.xhtml'/></navPoint><navPoint id='two' playOrder='2'><navLabel><text>Глава 2</text></navLabel><content src='two.xhtml'/></navPoint></navMap></ncx>"),
            Prefix + "EPUB/one.xhtml" => Html("<html xmlns='http://www.w3.org/1999/xhtml'><head><title>Глава 1</title></head><body><h1>Глава 1</h1><p>Первый текст</p><img src='image.png'/></body></html>"),
            Prefix + "EPUB/two.xhtml" => Html("<html xmlns='http://www.w3.org/1999/xhtml'><head><title>Глава 2</title></head><body><h1>Глава 2</h1><p>Второй текст</p></body></html>"),
            Prefix + "EPUB/image.png" => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Png) },
            _ => throw new InvalidOperationException("Неожиданный маршрут теста MyBook")
        };
    }

    private static HttpResponseMessage Html(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private const string Manifest = "<package xmlns='http://www.idpf.org/2007/opf' version='2.0' unique-identifier='id'><metadata xmlns:dc='http://purl.org/dc/elements/1.1/'><dc:identifier id='id'>test</dc:identifier><dc:title>Проверочная книга</dc:title><dc:language>ru</dc:language></metadata><manifest><item id='one' href='one.xhtml' media-type='application/xhtml+xml'/><item id='two' href='two.xhtml' media-type='application/xhtml+xml'/><item id='image' href='image.png' media-type='image/png'/><item id='style' href='style.css' media-type='text/css'/><item id='ncx' href='toc.ncx' media-type='application/x-dtbncx+xml'/></manifest><spine toc='ncx'><itemref idref='one'/><itemref idref='two'/></spine></package>";
}
