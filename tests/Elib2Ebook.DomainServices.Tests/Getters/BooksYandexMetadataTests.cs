using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.BooksYandex;
using Elib2Ebook.ExternalServices.BooksYandex.Getters;
using Elib2Ebook.ExternalServices.BooksYandex.Types;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class BooksYandexMetadataTests
{
    private const string Cookies = "Session_id=test-own-session; yandexuid=test-own-uid";

    // Минимальные поля из публичных ответов 29.11.2026, без личного library_card и аннотации.
    private const string TextCard = """
        {"book":{"uuid":"wdYJaEDp","title":"Краткая история времени","authors":"Стивен Хокинг",
        "authors_objects":[{"name":"Стивен Хокинг","uuid":"ZgDRXrS8"}],"language":"ru",
        "source_type":"html","linked_audiobook_uuids":[]}}
        """;
    private const string AudioCard = """
        {"audiobook":{"uuid":"v5XzsmJe","title":"Крестный отец","authors":[{"name":"Марио Пьюзо","uuid":"OVSjEuYS"}],
        "narrators":[{"name":"Максим Суханов","uuid":"RHK4JzHg"}],"language":"ru","duration":83655,"linked_book_uuids":[]}}
        """;

    [Fact]
    public async Task ActualTextMetadataWorksThroughCookieProxyToImportedEpubWithoutExtraRequests()
    {
        var requests = new List<string>();
        var handler = new AfAuditSupport.Handler(request =>
        {
            Assert.Equal("https", request.RequestUri!.Scheme);
            Assert.Equal("books.yandex.ru", request.RequestUri.Host);
            Assert.Equal(Cookies, Assert.Single(request.Headers.GetValues("Cookie")));
            Assert.False(request.Headers.Contains("auth-token"));
            requests.Add(request.RequestUri.AbsolutePath);
            return request.RequestUri.AbsolutePath switch
            {
                "/node-api/p/api/v5/books/wdYJaEDp" => Json(TextCard),
                "/node-api/p/api/v5/books/wdYJaEDp/content/v4" => Epub(),
                _ => throw new InvalidOperationException("Неожиданный запрос Яндекс Книг")
            };
        });
        using var config = AfAuditSupport.Config(handler, BrowserOptions());
        using var getter = new BooksYandexBooksGetter(config);
        await getter.Authorize();

        using var book = await getter.Get(new Uri("https://books.yandex.ru/books/wdYJaEDp"));

        Assert.Equal("Краткая история времени", book.Title);
        Assert.Equal("Стивен Хокинг", book.Author.Name);
        Assert.Equal("https://books.yandex.ru/authors/ZgDRXrS8", book.Author.Url.AbsoluteUri);
        Assert.Equal("ru", book.Lang);
        var chapter = Assert.Single(book.Chapters);
        Assert.Equal("Проверочная глава", chapter.Title);
        Assert.Contains("Тестовый текст импортированного EPUB", chapter.Content);
        Assert.Equal(new[] { "/node-api/p/api/v5/books/wdYJaEDp", "/node-api/p/api/v5/books/wdYJaEDp/content/v4" }, requests);
        Assert.Equal(2, handler.Calls);
        Assert.False(config.Client.DefaultRequestHeaders.Contains("Cookie"));
    }

    [Fact]
    public async Task ActualAudioMetadataKeepsArrayAuthorsNarratorsAndDuration()
    {
        var handler = new AfAuditSupport.Handler(request =>
        {
            Assert.Equal("/node-api/p/api/v5/audiobooks/v5XzsmJe", request.RequestUri!.AbsolutePath);
            return Json(AudioCard);
        });
        using var config = AfAuditSupport.Config(handler, BrowserOptions(noChapters: true));
        using var getter = new BooksYandexBooksGetter(config);
        await getter.Authorize();

        using var book = await getter.Get(new Uri("https://books.yandex.ru/audiobooks/v5XzsmJe"));

        Assert.Equal("Марио Пьюзо", book.Author.Name);
        Assert.Equal("https://books.yandex.ru/authors/OVSjEuYS", book.Author.Url.AbsoluteUri);
        Assert.Equal(new[] { "Максим Суханов" }, book.Narrators);
        Assert.Equal(83655d, book.AudioDurationSeconds);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("book")]
    [InlineData("audiobook")]
    [InlineData("comicbook")]
    public void StructuredAuthorsTakePriorityAndSkipEmptyNamesForEveryMediaType(string kind)
    {
        var payload = "{\"" + kind + "\":{\"authors\":\"Сокращённое имя\",\"authors_objects\":[null,{\"name\":\" \"},{\"name\":\"Полное имя\",\"uuid\":\"author-id\"}]}}";

        var author = Metadata(payload).GetAuthor();

        Assert.Equal("Полное имя", author.Name);
        Assert.Equal("author-id", author.Uuid);
    }

    [Theory]
    [InlineData("book")]
    [InlineData("audiobook")]
    [InlineData("comicbook")]
    public void EmptyStructuredAuthorsFallBackToFirstUsableLegacyName(string kind)
    {
        var payload = "{\"" + kind + "\":{\"authors_objects\":[null,{\"name\":\"\"}],\"authors\":[null,{\"name\":\"  \"},{\"name\":\"Автор\",\"uuid\":\"fallback-id\"}]}}";

        var author = Metadata(payload).GetAuthor();

        Assert.Equal("Автор", author.Name);
        Assert.Equal("fallback-id", author.Uuid);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"\"")]
    [InlineData("\"  \"")]
    public void NullAndEmptyPeopleFieldsAreNotInventedAuthors(string people)
    {
        var book = JsonSerializer.Deserialize<BooksYandexBook>("{\"authors\":" + people + ",\"narrators\":" + people + "}")!;

        Assert.Null(book.GetAuthor());
        Assert.DoesNotContain(book.Narrators ?? [], narrator => !string.IsNullOrWhiteSpace(narrator?.Name));
    }

    [Fact]
    public void NarratorStringIsKeptAsOneDisplayName()
    {
        var book = JsonSerializer.Deserialize<BooksYandexBook>("{\"narrators\":\"Чтец и театр\"}")!;

        var narrator = Assert.Single(book.Narrators);
        Assert.Equal("Чтец и театр", narrator.Name);
        Assert.Null(narrator.Uuid);
    }

    [Theory]
    [InlineData("authors", "true")]
    [InlineData("authors", "42")]
    [InlineData("narrators", "false")]
    [InlineData("narrators", "3.14")]
    [InlineData("authors", "[true]")]
    [InlineData("authors", "[123]")]
    [InlineData("authors", "{}")]
    [InlineData("authors_objects", "\"Автор\"")]
    [InlineData("authors_objects", "false")]
    public void UnexpectedPeopleTypesFailInsteadOfSilentlyDroppingMetadata(string property, string value)
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<BooksYandexBook>("{\"" + property + "\":" + value + "}"));
    }

    [Theory]
    [InlineData("\"Автор без профиля\"", "Автор без профиля")]
    [InlineData("[{\"name\":\"Автор без профиля\"}]", "Автор без профиля")]
    [InlineData("null", "BooksYandex")]
    [InlineData("[]", "BooksYandex")]
    public async Task NameOnlyOrAbsentAuthorDoesNotInventProfileUrl(string authors, string expected)
    {
        var handler = new AfAuditSupport.Handler(_ => Json("{\"book\":{\"uuid\":\"sample\",\"title\":\"Книга\",\"authors\":" + authors + "}}"));
        using var config = AfAuditSupport.Config(handler, BrowserOptions(noChapters: true));
        using var getter = new BooksYandexBooksGetter(config);
        await getter.Authorize();

        using var book = await getter.Get(new Uri("https://books.yandex.ru/books/sample"));

        Assert.Equal(expected, book.Author.Name);
        Assert.Null(book.Author.Url);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task InvalidHttp200CardDoesNotTriggerContentDownloadOrMetadataRetry()
    {
        var handler = new AfAuditSupport.Handler(_ => Json("{\"book\":{\"uuid\":\"sample\",\"authors\":true}}"));
        using var config = AfAuditSupport.Config(handler, BrowserOptions());
        using var getter = new BooksYandexBooksGetter(config);
        await getter.Authorize();

        await Assert.ThrowsAsync<JsonException>(() => getter.Get(new Uri("https://books.yandex.ru/books/sample")));

        Assert.Equal(1, handler.Calls);
    }

    private static BookmateBookBase Metadata(string payload)
    {
        var response = JsonSerializer.Deserialize<BooksYandexResponse>(payload)!;
        return (BookmateBookBase)response.Book ?? (BookmateBookBase)response.AudioBook ?? response.Comicbook;
    }

    private static Options BrowserOptions(bool noChapters = false) => new()
    {
        Timeout = 30, NoChapters = noChapters,
        SiteSession = new SiteAuthSession(BooksYandexSession.Kind, Cookies, "books.yandex.ru")
    };

    private static HttpResponseMessage Json(string payload) => new(HttpStatusCode.OK)
        { Content = new StringContent(payload, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Epub()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            Add("mimetype", "application/epub+zip");
            Add("META-INF/container.xml", "<container version='1.0' xmlns='urn:oasis:names:tc:opendocument:xmlns:container'><rootfiles><rootfile full-path='book.opf' media-type='application/oebps-package+xml'/></rootfiles></container>");
            Add("book.opf", "<package xmlns='http://www.idpf.org/2007/opf' version='2.0' unique-identifier='id'><metadata xmlns:dc='http://purl.org/dc/elements/1.1/'><dc:identifier id='id'>fixture</dc:identifier><dc:title>Проверочная книга</dc:title><dc:language>ru</dc:language></metadata><manifest><item id='one' href='one.xhtml' media-type='application/xhtml+xml'/><item id='ncx' href='toc.ncx' media-type='application/x-dtbncx+xml'/></manifest><spine toc='ncx'><itemref idref='one'/></spine></package>");
            Add("toc.ncx", "<ncx xmlns='http://www.daisy.org/z3986/2005/ncx/' version='2005-1'><head><meta name='dtb:uid' content='fixture'/></head><docTitle><text>Проверочная книга</text></docTitle><navMap><navPoint id='one' playOrder='1'><navLabel><text>Проверочная глава</text></navLabel><content src='one.xhtml'/></navPoint></navMap></ncx>");
            Add("one.xhtml", "<html xmlns='http://www.w3.org/1999/xhtml'><head><title>Проверочная глава</title></head><body><h1>Проверочная глава</h1><p>Тестовый текст импортированного EPUB.</p></body></html>");
            void Add(string path, string content)
            {
                using var target = archive.CreateEntry(path).Open();
                target.Write(Encoding.UTF8.GetBytes(content));
            }
        }
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(stream.ToArray()) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/epub+zip");
        response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = "fixture.epub" };
        return response;
    }
}
