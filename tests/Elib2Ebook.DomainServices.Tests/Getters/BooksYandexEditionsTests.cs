using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.ExternalServices.BooksYandex.Getters;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class BooksYandexEditionsTests
{
    [Fact]
    public async Task AudioNeuromancerUsesCatalogVariantInsteadOfStaleUploadedLinkedBook()
    {
        using var fixture = new Fixture(path => path switch
        {
            "/api/v5/audiobooks/ewOQiBwg" => Card("audiobook", "ewOQiBwg", books: ["K666OBSe"]),
            "/api/v5/books/UOCYk41n" => Card("book", "UOCYk41n", books: ["K666OBSe"]),
            _ => throw new InvalidOperationException("Устаревшая пользовательская загрузка не должна запрашиваться.")
        }, query => Variants(query, [("TextBook", "UOCYk41n")]));

        var editions = await fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/audiobooks/ewOQiBwg"));

        Assert.Equal(new[] { "https://books.yandex.ru/audiobooks/ewOQiBwg", "https://books.yandex.ru/books/UOCYk41n" },
            editions.Select(edition => edition.Url.AbsoluteUri));
        Assert.True(editions[0].IsOriginal);
        Assert.Equal("AudioBook", Assert.Single(fixture.Queries).Type);
        Assert.Equal(2, fixture.Requests.Count);
    }

    [Fact]
    public async Task UploadedTextKeepsOriginalAndOffersOfficialCatalogTextAndAudio()
    {
        using var fixture = new Fixture(path => path switch
        {
            "/api/v5/books/K666OBSe" => Card("book", "K666OBSe", audio: ["ewOQiBwg"]),
            "/api/v5/books/UOCYk41n" => Card("book", "UOCYk41n"),
            "/api/v5/audiobooks/ewOQiBwg" => Card("audiobook", "ewOQiBwg", books: ["K666OBSe"]),
            _ => throw new InvalidOperationException("Неожиданный запрос.")
        }, query => Variants(query, [("AudioBook", "ewOQiBwg"), ("TextBook", "UOCYk41n")]));

        var editions = await fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/books/K666OBSe"));

        Assert.Equal(new[] { "https://books.yandex.ru/books/K666OBSe", "https://books.yandex.ru/audiobooks/ewOQiBwg", "https://books.yandex.ru/books/UOCYk41n" },
            editions.Select(edition => edition.Url.AbsoluteUri));
        Assert.Single(editions, edition => edition.IsOriginal);
        Assert.Single(fixture.Queries);
        Assert.Equal(3, fixture.Requests.Count);
    }

    [Fact]
    public async Task AllPagesAreReadDeduplicatedAndDoNotStartAnotherGraphTraversal()
    {
        using var fixture = new Fixture(path =>
        {
            var parts = path.Split('/');
            return Card(parts[3] == "audiobooks" ? "audiobook" : "book", parts[4], books: ["MustNotBeFetched"], audio: ["AlsoNotFetched"]);
        }, query => query.Cursor switch
        {
            "" => Variants(query, [], "page-2"),
            "page-2" => Variants(query, [("TextBook", "Text1"), ("TextBook", "Text2"), ("AudioBook", "Audio1"), ("ComicBook", "Comic1")], "page-3"),
            "page-3" => Variants(query, [("AudioBook", "Audio1"), ("TextBook", "Text2"), ("AudioBook", "Text1"), ("TextSerial", "Serial1")]),
            _ => throw new InvalidOperationException("Неожиданная страница.")
        });

        var editions = await fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/books/Text1"));

        Assert.Equal(new[] { "https://books.yandex.ru/books/Text1", "https://books.yandex.ru/books/Text2",
            "https://books.yandex.ru/audiobooks/Audio1", "https://books.yandex.ru/audiobooks/Text1", "https://books.yandex.ru/serials/Serial1" },
            editions.Select(edition => edition.Url.AbsoluteUri));
        Assert.Equal(new[] { "", "page-2", "page-3" }, fixture.Queries.Select(query => query.Cursor));
        Assert.Equal(5, fixture.Requests.Count);
    }

    [Fact]
    public async Task EmptyOfficialVariantsDoNotFallBackToStaleLinksOrSearchByTitle()
    {
        using var fixture = new Fixture(_ => Card("book", "Text1", books: ["Stale1"], audio: ["StaleAudio1"]), query => Variants(query, []));

        var edition = Assert.Single(await fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/books/Text1")));

        Assert.True(edition.IsOriginal);
        Assert.Single(fixture.Requests);
        Assert.Single(fixture.Queries);
    }

    [Fact]
    public async Task SendsExactWhitelistedOfficialDocument()
    {
        using var fixture = new Fixture(_ => Card("book", "Text1"));

        await fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/books/Text1"));

        // Документ, принятый публичным GraphQL 06.12.2026. Сокращённый запрос без
        // фрагментов/__typename отвергается сервером «Whitelist: query not found».
        var query = Assert.Single(fixture.Queries);
        Assert.Equal("AF6F25C3E1D18DB6E094781E6BB0A99BC6525AF893C5121EA982ACA0179A1C00",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(query.Document))));
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("textBook")]
    [InlineData("")]
    public async Task RejectsUnknownVariantType(string type)
    {
        using var fixture = new Fixture(_ => Card("book", "Text1"), query => Variants(query, [(type, "Other1")]));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/books/Text1")));
        Assert.Single(fixture.Requests);
        Assert.Single(fixture.Queries);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"errors\":[{\"message\":\"private server details\"}],\"data\":{}}")]
    [InlineData("{\"data\":{\"textBook\":null}}")]
    [InlineData("{\"data\":{\"textBook\":{\"__typename\":\"AudioBook\",\"book\":{\"initUuid\":\"Text1\"}}}}")]
    [InlineData("{\"data\":{\"textBook\":{\"__typename\":\"TextBook\",\"book\":{\"initUuid\":\"Other1\"}}}}")]
    [InlineData("{\"data\":{\"textBook\":{\"__typename\":\"TextBook\",\"book\":{\"initUuid\":\"Text1\",\"relations\":{\"variants\":{\"page\":null,\"cursor\":\"\"}}}}}}")]
    [InlineData("{\"data\":{\"textBook\":{\"__typename\":\"TextBook\",\"book\":{\"initUuid\":\"Text1\",\"relations\":{\"variants\":{\"page\":[],\"cursor\":null}}}}}}")]
    public async Task RejectsBrokenGraphQlResponseWithoutFallbackOrRawServerError(string payload)
    {
        using var fixture = new Fixture(_ => Card("book", "Text1", audio: ["Stale1"]), _ => Json(payload));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/books/Text1")));

        Assert.DoesNotContain("private server details", error.Message);
        Assert.Single(fixture.Requests);
        Assert.Single(fixture.Queries);
    }

    [Fact]
    public async Task RepeatedCursorFailsInsteadOfReturningPartialChoices()
    {
        using var fixture = new Fixture(_ => Card("book", "Text1"), query => Variants(query, [("AudioBook", "Audio1")], "same-cursor"));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/books/Text1")));
        Assert.Single(fixture.Requests);
        Assert.Equal(2, fixture.Queries.Count);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(404)]
    public async Task GraphQlHttpFailureDoesNotFallBackToLegacyLinks(int status)
    {
        using var fixture = new Fixture(_ => Card("book", "Text1", books: ["OldText1"], audio: ["OldAudio1"]),
            _ => new HttpResponseMessage((HttpStatusCode)status));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/books/Text1")));
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Single(fixture.Requests);
        Assert.Single(fixture.Queries);
    }

    [Fact]
    public async Task CancellationBetweenPagesDoesNotFetchMorePagesOrLinkedMetadata()
    {
        using var cancel = new CancellationTokenSource();
        using var fixture = new Fixture(_ => Card("book", "Text1"), query =>
        {
            cancel.Cancel();
            return Variants(query, [("AudioBook", "Audio1")], "next-page");
        });
        fixture.Config.CancellationToken = cancel.Token;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Getter.GetEditionsAsync(new Uri("https://books.yandex.ru/books/Text1")));
        Assert.Single(fixture.Requests);
        Assert.Single(fixture.Queries);
    }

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
    public async Task KeepsEveryOfficialVariantDeduplicatesByKindAndIdAndDoesNotFollowSecondLevelLinks()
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

    private sealed record VariantQuery(string Type, string Id, string Cursor, string Document)
    {
        public string Field => Type switch { "AudioBook" => "audioBook", "TextSerial" => "textSerial", _ => "textBook" };
    }

    private static HttpResponseMessage Variants(VariantQuery query, (string Type, string Id)[] items, string nextCursor = "")
        => AfAuditSupport.Json(new
        {
            data = new Dictionary<string, object>
            {
                [query.Field] = new
                {
                    __typename = query.Type,
                    book = new
                    {
                        initUuid = query.Id,
                        relations = new
                        {
                            variants = new
                            {
                                cursor = nextCursor,
                                page = items.Select(item => new { __typename = item.Type, book = new { initUuid = item.Id } }).ToArray()
                            }
                        }
                    }
                }
            }
        });

    private sealed class Fixture : IDisposable
    {
        public readonly List<string> Requests = [];
        public readonly List<VariantQuery> Queries = [];
        public readonly AfAuditSupport.AuditLogger Logger = new();
        public BookGetterConfig Config { get; }
        public BooksYandexBooksGetter Getter { get; }

        public Fixture(Func<string, HttpResponseMessage> respond, Func<VariantQuery, HttpResponseMessage> respondVariants = null)
        {
            JsonElement? originalCard = null;
            var handler = new AfAuditSupport.Handler(request =>
            {
                Assert.Equal("https", request.RequestUri!.Scheme);
                Assert.True(request.RequestUri.IsDefaultPort);
                Assert.Equal("", request.RequestUri.Query);
                Assert.False(request.Headers.Contains("Cookie"));
                Assert.False(request.Headers.Contains("auth-token"));
                Assert.Null(request.Headers.Authorization);
                var path = request.RequestUri.AbsolutePath;
                if (path == "/node-api/p-graphql/")
                {
                    Assert.Equal(HttpMethod.Post, request.Method);
                    Assert.Equal("books.yandex.ru", request.RequestUri.Host);
                    using var document = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                    var root = document.RootElement;
                    var operation = root.GetProperty("operationName").GetString()!;
                    var type = operation switch
                    {
                        "TextBookVariants" => "TextBook", "AudioBookVariants" => "AudioBook", "TextSerialVariants" => "TextSerial",
                        _ => throw new InvalidOperationException("Неизвестный официальный запрос.")
                    };
                    var variables = root.GetProperty("variables");
                    Assert.Equal(20, variables.GetProperty("step").GetInt32());
                    var query = new VariantQuery(type, variables.GetProperty("uuid").GetString()!, variables.GetProperty("cursor").GetString()!, root.GetProperty("query").GetString()!);
                    Assert.Contains($"query {operation}(", query.Document);
                    Assert.Contains($"  {query.Field}(uuid: $uuid)", query.Document);
                    Queries.Add(query);
                    if (respondVariants != null) return respondVariants(query);

                    // Существующие проверки карточек используют те же тестовые ID для
                    // ответа variants. Реальный загрузчик legacy-поля больше не читает;
                    // несовпадение legacy/variants покрыто отдельными регрессиями ниже.
                    var items = new List<(string Type, string Id)>();
                    foreach (var (field, itemType) in new[] { ("linked_book_uuids", "TextBook"), ("linked_audiobook_uuids", "AudioBook") })
                        if (originalCard is { } card && card.TryGetProperty(field, out var links) && links.ValueKind == JsonValueKind.Array)
                            items.AddRange(links.EnumerateArray().Select(value => (itemType, value.GetString())));
                    return Variants(query, items.ToArray());
                }
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("api.bookmate.ru", request.RequestUri.Host);
                Assert.Matches("^/api/v5/(books|audiobooks|serials)/[A-Za-z0-9]+$", path);
                Requests.Add(path);
                var response = respond(path);
                if (originalCard == null && response.IsSuccessStatusCode && response.Content != null)
                {
                    using var document = JsonDocument.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                    if (document.RootElement.ValueKind == JsonValueKind.Object)
                        foreach (var field in new[] { "book", "audiobook" })
                            if (document.RootElement.TryGetProperty(field, out var card) && card.ValueKind == JsonValueKind.Object)
                            {
                                originalCard = card.Clone();
                                break;
                            }
                }
                return response;
            });
            Config = AfAuditSupport.Config(handler, logger: Logger);
            Getter = new BooksYandexBooksGetter(Config);
        }

        public void Dispose() => Getter.Dispose();
    }
}
