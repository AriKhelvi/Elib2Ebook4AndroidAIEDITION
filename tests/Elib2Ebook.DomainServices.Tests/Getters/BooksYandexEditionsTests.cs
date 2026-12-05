using System.Net;
using System.Text;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.ExternalServices.BooksYandex.Getters;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class BooksYandexEditionsTests
{
    [Theory]
    [InlineData("books", "Text1", BookContentKind.Text)]
    [InlineData("audiobooks", "Audio1", BookContentKind.Audio)]
    public async Task DiscoversBothDirectionsWithoutAuthorizationOrAnyContentRequest(string path, string id, BookContentKind kind)
    {
        using var fixture = new Fixture(request => request switch
        {
            "/api/v5/books/Text1" => Card("book", "Text1", audio: ["Audio1"]),
            "/api/v5/audiobooks/Audio1" => Card("audiobook", "Audio1", books: ["Text1"], duration: 12345),
            _ => throw new InvalidOperationException("Запрошено содержимое вместо карточки издания.")
        });
        await fixture.Getter.Init();
        IBookEditionProvider provider = fixture.Getter;

        var editions = await provider.GetEditionsAsync(new Uri($"http://BOOKS.YANDEX.RU/{path}/test-title-{id}?source=share#page"));

        Assert.Equal(2, editions.Count);
        Assert.Equal(kind, editions[0].Kind);
        Assert.True(editions[0].IsOriginal);
        Assert.False(editions[1].IsOriginal);
        // API не сообщает предпочтительное издание: выбор не подменяется первой аудиоверсией.
        Assert.All(editions, edition => Assert.False(edition.IsPreferred));
        var text = Assert.Single(editions, edition => edition.Kind == BookContentKind.Text);
        Assert.Equal("https://books.yandex.ru/books/Text1", text.Url.AbsoluteUri);
        Assert.Equal("Издание Text1", text.Title);
        Assert.Equal("Автор Text1", text.Author);
        Assert.Null(text.DurationSeconds);
        var audio = Assert.Single(editions, edition => edition.Kind == BookContentKind.Audio);
        Assert.Equal("https://books.yandex.ru/audiobooks/Audio1", audio.Url.AbsoluteUri);
        Assert.Equal("Издание Audio1", audio.Title);
        Assert.Equal("Автор Audio1", audio.Author);
        Assert.Equal(new[] { "Чтец Audio1" }, audio.Narrators);
        Assert.Equal(12345d, audio.DurationSeconds);
        Assert.Equal(new[]
        {
            $"/api/v5/{path}/{id}",
            kind == BookContentKind.Text ? "/api/v5/audiobooks/Audio1" : "/api/v5/books/Text1"
        }, fixture.Requests);
        Assert.Empty(fixture.Logger.Warnings);
    }

    [Fact]
    public async Task KeepsEveryDirectEditionDeduplicatesByKindAndIdAndDoesNotFollowSecondLevelLinks()
    {
        using var fixture = new Fixture(request => request switch
        {
            "/api/v5/books/Text1" => Card("book", "Text1", books: ["Text1", "Text2", "Text2"], audio: ["Audio2", "Audio1", "Audio2", "Text1"]),
            "/api/v5/books/Text2" => Card("book", "Text2", books: ["UnexpectedText"], audio: ["UnexpectedAudio"]),
            "/api/v5/audiobooks/Audio2" => Card("audiobook", "Audio2", books: ["UnexpectedText"], audio: ["UnexpectedAudio"]),
            "/api/v5/audiobooks/Audio1" => Card("audiobook", "Audio1", books: ["Text1"], duration: 111),
            "/api/v5/audiobooks/Text1" => Card("audiobook", "Text1", books: ["Text1"], duration: 222),
            _ => throw new InvalidOperationException("Повторный обход связанных изданий недопустим.")
        });

        var editions = await fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/books/Text1"));

        Assert.Equal(new[]
        {
            "https://books.yandex.ru/books/Text1", "https://books.yandex.ru/books/Text2",
            "https://books.yandex.ru/audiobooks/Audio2", "https://books.yandex.ru/audiobooks/Audio1",
            "https://books.yandex.ru/audiobooks/Text1"
        }, editions.Select(edition => edition.Url.AbsoluteUri));
        Assert.Equal(5, fixture.Requests.Count);
        Assert.Single(editions, edition => edition.IsOriginal);
        Assert.Equal(new[] { "Чтец Audio2" }, editions[2].Narrators);
        Assert.Equal(new[] { "Чтец Audio1" }, editions[3].Narrators);
    }

    [Fact]
    public async Task MissingLinkedFieldsReturnsOnlyOriginalWithoutSearchingByTitle()
    {
        using var fixture = new Fixture(_ => Json("""
            {"book":{"uuid":"Text1","title":"Название без связанных версий","authors":"Автор"}}
            """));

        var editions = await fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/books/Text1"));

        var edition = Assert.Single(editions);
        Assert.True(edition.IsOriginal);
        Assert.Equal("Название без связанных версий", edition.Title);
        Assert.Empty(edition.Narrators);
        Assert.Single(fixture.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("../outside")]
    [InlineData("https://outside.invalid/secret")]
    [InlineData("bad%2fpath")]
    [InlineData("bad?token=value")]
    [InlineData("bad\r\nheader")]
    [InlineData("bad-id")]
    public async Task RejectsInvalidLinkedIdsBeforeMakingAnyLinkedRequest(string invalidId)
    {
        using var fixture = new Fixture(_ => Card("book", "Text1", audio: ["Good1", invalidId]));

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/books/Text1")));

        Assert.Equal(new[] { "/api/v5/books/Text1" }, fixture.Requests);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"audiobook\":{\"uuid\":\"Text1\",\"title\":\"Другая версия\"}}")]
    [InlineData("{\"comicbook\":{\"uuid\":\"Text1\",\"title\":\"Комикс\"}}")]
    [InlineData("{\"book\":{\"uuid\":\"Other1\",\"title\":\"Другая книга\"}}")]
    [InlineData("{\"book\":{\"uuid\":\"text1\",\"title\":\"Иной регистр UUID\"}}")]
    [InlineData("{\"book\":{\"uuid\":\"Text1\",\"title\":\" \"}}")]
    [InlineData("{\"book\":{\"title\":\"Без UUID\"}}")]
    [InlineData("{\"book\":{\"uuid\":\"Text1\",\"title\":\"Текст\"},\"audiobook\":{\"uuid\":\"Text1\",\"title\":\"Звук\"}}")]
    public async Task RejectsWrongOriginalIdentityOrKindInsteadOfReturningInventedChoice(string payload)
    {
        using var fixture = new Fixture(_ => Json(payload));

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/books/Text1")));

        Assert.Single(fixture.Requests);
    }

    [Theory]
    [InlineData("books", "book", "Text1", "audiobook", "Audio1", "book", "Audio1")]
    [InlineData("books", "book", "Text1", "audiobook", "Audio1", "audiobook", "Other1")]
    [InlineData("audiobooks", "audiobook", "Audio1", "book", "Text1", "audiobook", "Text1")]
    [InlineData("audiobooks", "audiobook", "Audio1", "book", "Text1", "book", "Other1")]
    public async Task RejectsWrongLinkedIdentityOrKindInEitherDirection(string path, string kind, string id, string linkedKind,
        string linkedId, string actualKind, string actualId)
    {
        using var fixture = new Fixture(request => request == $"/api/v5/{path}/{id}"
            ? Card(kind, id, books: linkedKind == "book" ? [linkedId] : [], audio: linkedKind == "audiobook" ? [linkedId] : [])
            : Card(actualKind, actualId));

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Getter.GetEditionsAsync(new Uri($"https://books.yandex.ru/{path}/{id}")));

        Assert.Equal(2, fixture.Requests.Count);
    }

    [Theory]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(429, false)]
    [InlineData(404, false)]
    [InlineData(401, true)]
    [InlineData(403, true)]
    [InlineData(429, true)]
    public async Task PreservesHttpFailureWithoutRetryFallbackOrPartialChoice(int status, bool linked)
    {
        using var fixture = new Fixture(request => linked && request == "/api/v5/books/Text1"
            ? Card("book", "Text1", audio: ["Audio1", "Audio2"])
            : new HttpResponseMessage((HttpStatusCode)status));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/books/Text1")));

        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Equal(linked ? 2 : 1, fixture.Requests.Count);
        Assert.Empty(fixture.Logger.Warnings);
    }

    [Fact]
    public async Task MissingLinkedCardIsWarnedAndSkippedButOtherExplicitChoicesRemain()
    {
        using var fixture = new Fixture(request => request switch
        {
            "/api/v5/books/Text1" => Card("book", "Text1", audio: ["Missing1", "Audio1"]),
            "/api/v5/audiobooks/Missing1" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "/api/v5/audiobooks/Audio1" => Card("audiobook", "Audio1"),
            _ => throw new InvalidOperationException("Неожиданный запрос.")
        });

        var editions = await fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/books/Text1"));

        Assert.Equal(2, editions.Count);
        Assert.Equal("https://books.yandex.ru/audiobooks/Audio1", editions[1].Url.AbsoluteUri);
        Assert.Equal(3, fixture.Requests.Count);
        var warning = Assert.Single(fixture.Logger.Warnings);
        Assert.Contains("404", warning);
        Assert.Contains("Missing1", warning);
    }

    [Fact]
    public async Task Serial404FallsBackToTextMetadataAndKeepsLinkedAudio()
    {
        using var fixture = new Fixture(request => request switch
        {
            "/api/v5/serials/Text1" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "/api/v5/books/Text1" => Card("book", "Text1", audio: ["Audio1"]),
            "/api/v5/audiobooks/Audio1" => Card("audiobook", "Audio1"),
            _ => throw new InvalidOperationException("Неожиданный запрос.")
        });

        var editions = await fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/serials/Text1"));

        Assert.Equal(2, editions.Count);
        Assert.Equal("https://books.yandex.ru/serials/Text1", editions[0].Url.AbsoluteUri);
        Assert.Equal(new[] { "/api/v5/serials/Text1", "/api/v5/books/Text1", "/api/v5/audiobooks/Audio1" }, fixture.Requests);
    }

    [Fact]
    public async Task OriginalSerialKeepsItsWorkingRouteWhenBooksMetadataDoesNotExist()
    {
        using var fixture = new Fixture(request => request switch
        {
            "/api/v5/serials/Serial1" => Card("book", "Serial1"),
            "/api/v5/books/Serial1" => new HttpResponseMessage(HttpStatusCode.NotFound),
            _ => throw new InvalidOperationException("Неожиданный запрос.")
        });

        var editions = await fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/serials/story-Serial1"));

        var original = Assert.Single(editions);
        Assert.True(original.IsOriginal);
        Assert.Equal(BookContentKind.Text, original.Kind);
        Assert.Equal("https://books.yandex.ru/serials/Serial1", original.Url.AbsoluteUri);
        Assert.Equal(new[] { "/api/v5/serials/Serial1" }, fixture.Requests);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    public async Task SerialAccessFailureDoesNotProbeAnotherEndpoint(int status)
    {
        using var fixture = new Fixture(_ => new HttpResponseMessage((HttpStatusCode)status));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/serials/Text1")));

        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Equal(new[] { "/api/v5/serials/Text1" }, fixture.Requests);
    }

    [Theory]
    [InlineData("https://outside.invalid/books/Text1")]
    [InlineData("https://books.yandex.ru/comicbooks/Text1")]
    [InlineData("https://books.yandex.ru:444/books/Text1")]
    [InlineData("https://user:password@books.yandex.ru/books/Text1")]
    [InlineData("ftp://books.yandex.ru/books/Text1")]
    public async Task InvalidOriginalAddressIsRejectedWithoutAnyRequest(string url)
    {
        using var fixture = new Fixture(_ => throw new InvalidOperationException("Не должно быть запроса."));

        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Getter.GetEditionsAsync(new Uri(url)));

        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task CancellationIsObservedBeforeMetadataRequest()
    {
        using var fixture = new Fixture(_ => throw new InvalidOperationException("Не должно быть запроса."));
        fixture.Config.CancellationToken = new CancellationToken(canceled: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/books/Text1")));

        Assert.Empty(fixture.Requests);
    }

    private static HttpResponseMessage Card(string kind, string id, string[] books = null, string[] audio = null, double? duration = null)
        => AfAuditSupport.Json(new Dictionary<string, object>
        {
            [kind] = new
            {
                uuid = id, title = $"Издание {id}", authors = $"Сокращённый автор {id}",
                authors_objects = new[] { new { name = $"Автор {id}" } },
                narrators = kind == "audiobook" ? new[] { new { name = $"Чтец {id}" } } : [],
                duration, linked_book_uuids = books, linked_audiobook_uuids = audio,
                // Даже при доступных обложке и тексте этап выбора не должен их загружать.
                cover = new { large = "https://cover.invalid/image.jpg" },
                content_url = "https://content.invalid/book.epub", can_be_read = true,
                can_be_listened = true, access_restrictions = Array.Empty<string>()
            }
        });

    private static HttpResponseMessage Json(string payload) => new(HttpStatusCode.OK)
        { Content = new StringContent(payload, Encoding.UTF8, "application/json") };

    private sealed class Fixture : IDisposable
    {
        public readonly List<string> Requests = [];
        public readonly AfAuditSupport.AuditLogger Logger = new();
        public BookGetterConfig Config { get; }
        public BooksYandexBooksGetter Getter { get; }

        public Fixture(Func<string, HttpResponseMessage> respond)
        {
            var handler = new AfAuditSupport.Handler(request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("https", request.RequestUri!.Scheme);
                Assert.Equal("api.bookmate.ru", request.RequestUri.Host);
                Assert.True(request.RequestUri.IsDefaultPort);
                Assert.Equal("", request.RequestUri.Query);
                Assert.False(request.Headers.Contains("Cookie"));
                Assert.False(request.Headers.Contains("auth-token"));
                Assert.Null(request.Headers.Authorization);
                var path = request.RequestUri.AbsolutePath;
                Assert.Matches("^/api/v5/(books|audiobooks|serials)/[A-Za-z0-9]+$", path);
                Requests.Add(path);
                return respond(path);
            });
            Config = AfAuditSupport.Config(handler, logger: Logger);
            Getter = new BooksYandexBooksGetter(Config);
        }

        public void Dispose() => Getter.Dispose();
    }
}
