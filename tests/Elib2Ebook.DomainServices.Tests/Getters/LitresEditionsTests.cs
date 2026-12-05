using System.Net;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.ExternalServices.Litres;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class LitresEditionsTests
{
    [Fact]
    public async Task TextBookOffersDistinctNarrationsAndSitePreferredPairWithoutDownloadingContent()
    {
        using var fixture = new Fixture(_ => Metadata(new
        {
            id = 100, art_type = 0, title = "Книга", url = "/book/author/kniga-100/",
            persons = new[] { Person("author", "Автор") },
            linked_arts = new object[]
            {
                new { id = 201, art_type = 1, title = "Книга", url = "/audiobook/author/kniga-201/", persons = new[] { Person("reader", "Первый чтец") } },
                new { id = 202, art_type = 1, title = "Книга", url = "/audiobook/author/kniga-202/", persons = new[] { Person("reader", "Второй чтец"), Person("reader", "Второй чтец") }, additional_info = new { current_pages_or_seconds = 3600 } },
                Art(201, 1), Art(100, 0), Art(300, 4),
                new { id = 203, art_type = 1, title = "Книга", availability = 0, my_art_status = 0, is_free = false }
            },
            alternative_versions = new[] { new { id = 202, art_type = 1, link_type = "SYNCED" } }
        }));

        var editions = await fixture.Resolve("https://www.litres.ru/book/author/kniga-100/");

        Assert.Equal(4, editions.Count);
        var original = editions[0];
        Assert.True(original.IsOriginal);
        Assert.Equal(BookContentKind.Text, original.Kind);
        Assert.Equal("Автор", original.Author);
        Assert.Empty(original.Narrators);
        var preferred = Assert.Single(editions, edition => edition.IsPreferred);
        Assert.Equal("https://www.litres.ru/audiobook/author/kniga-202/", preferred.Url.AbsoluteUri);
        Assert.Equal(new[] { "Второй чтец" }, preferred.Narrators);
        Assert.Equal(3600d, preferred.DurationSeconds);
        Assert.Equal("https://www.litres.ru/audiobook/author/kniga-201/",
            Assert.Single(editions, edition => edition.Narrators.Contains("Первый чтец")).Url.AbsoluteUri);
        // Наличие карточки не означает право скачать: вариант с закрытым доступом не исчезает.
        Assert.Contains(editions, edition => edition.Url.AbsolutePath == "/audiobook/203/");
        Assert.Equal(new[] { 100L }, fixture.RequestedIds);
    }

    [Fact]
    public async Task AudioBookOffersItsTextPairAndKeepsOriginalAudioKind()
    {
        using var fixture = new Fixture(_ => Metadata(new
        {
            id = 200, art_type = 1, title = "Аудиокнига", persons = new[] { Person("reader", "Чтец") },
            linked_arts = new object[] { Art(100, 0), Art(300, 4) },
            alternative_versions = new[] { new { id = 100, art_type = 0, link_type = "SYNCED" } }
        }));

        var editions = await fixture.Resolve("https://www.litres.ru/audiobook/200/");

        Assert.Equal(2, editions.Count);
        var original = Assert.Single(editions, edition => edition.IsOriginal);
        Assert.Equal(BookContentKind.Audio, original.Kind);
        Assert.Equal("/audiobook/200/", original.Url.AbsolutePath);
        Assert.Equal(new[] { "Чтец" }, original.Narrators);
        var text = Assert.Single(editions, edition => edition.IsPreferred);
        Assert.Equal(BookContentKind.Text, text.Kind);
        Assert.Equal("/book/100/", text.Url.AbsolutePath);
        Assert.Equal(new[] { 200L }, fixture.RequestedIds);
    }

    [Fact]
    public async Task MissingPreferredCardIsFetchedOnceWithoutFollowingItsOwnLinks()
    {
        using var fixture = new Fixture(id => id switch
        {
            100 => Metadata(new
            {
                id = 100, art_type = 0, title = "Книга", linked_arts = Array.Empty<object>(),
                alternative_version = new { id = 200, link_type = "SYNCED" },
                alternative_versions = new[] { new { id = 200, art_type = 1 } }
            }),
            200 => Metadata(new
            {
                id = 200, art_type = 1, title = "Озвученная книга", persons = new[] { Person("reader", "Чтец") },
                linked_arts = new[] { Art(999, 0) }, alternative_version = new { id = 999 }
            }),
            _ => throw new InvalidOperationException("Не следует обходить все связанные книги рекурсивно")
        });

        var editions = await fixture.Resolve();

        Assert.Equal(2, editions.Count);
        Assert.Equal("Озвученная книга", Assert.Single(editions, edition => edition.IsPreferred).Title);
        Assert.Equal(new[] { 100L, 200L }, fixture.RequestedIds);
    }

    [Fact]
    public async Task LegacyPreferredReferenceCanFillMissingTypeFromItsOwnMetadata()
    {
        using var fixture = new Fixture(id => Metadata(id == 100
            ? new { id = 100, art_type = 0, title = "Книга", linked_arts = new[] { new { id = 200, title = "Книга" } }, alternative_version = new { id = 200 } }
            : (object)new { id = 200, art_type = 1, title = "Аудиокнига" }));

        var editions = await fixture.Resolve();

        Assert.Equal(BookContentKind.Audio, Assert.Single(editions, edition => edition.IsPreferred).Kind);
        Assert.Equal(new[] { 100L, 200L }, fixture.RequestedIds);
    }

    [Fact]
    public async Task InvalidAndUnknownKindsAreNotGuessedFromUrlsOrDefaultEnumValue()
    {
        using var fixture = new Fixture(_ => Metadata(new
        {
            id = 100, title = "Без art_type", url = "/book/100/",
            linked_arts = new object[]
            {
                null, Art(0, 0), Art(-1, 1), Art(200, 4), Art(201, 99),
                new { id = 202, title = "Неизвестный тип", url = "/audiobook/202/" },
                new { id = 203, art_type = 0, title = " " }, Art(204, 1), Art(204, 1)
            },
            alternative_versions = new object[] { null, new { id = 0 }, new { id = -5 }, new { id = 205, art_type = 4 }, new { id = 206, art_type = 99 } }
        }));

        var editions = await fixture.Resolve();

        var only = Assert.Single(editions);
        Assert.Equal(BookContentKind.Audio, only.Kind);
        Assert.False(only.IsOriginal);
        Assert.False(only.IsPreferred);
        Assert.Equal("/audiobook/204/", only.Url.AbsolutePath);
        Assert.Equal(new[] { 100L }, fixture.RequestedIds);
    }

    [Theory]
    [InlineData("https://elsewhere.test/audiobook/200/", "/audiobook/200/")]
    [InlineData("http://www.litres.ru/audiobook/200/", "/audiobook/200/")]
    [InlineData("/book/200/", "/audiobook/200/")]
    [InlineData("/audiobook/999/", "/audiobook/200/")]
    [InlineData("https://litres.ru/audiobook/author/title-200/?tracking=value#sample", "/audiobook/author/title-200/")]
    public async Task ReturnedUrlsKeepCanonicalHostCorrectTypeAndMatchingId(string apiUrl, string expectedPath)
    {
        using var fixture = new Fixture(_ => Metadata(new
        {
            id = 100, art_type = 0, title = "Книга",
            linked_arts = new[] { new { id = 200, art_type = 1, title = "Аудиокнига", url = apiUrl } }
        }));

        var audio = Assert.Single(await fixture.Resolve(), edition => edition.Kind == BookContentKind.Audio);

        Assert.Equal("https://www.litres.ru" + expectedPath, audio.Url.AbsoluteUri);
        Assert.Equal(new[] { 100L }, fixture.RequestedIds);
    }

    [Fact]
    public async Task UnavailablePreferredCardIsSkippedWithWarningAndOriginalRemains()
    {
        using var fixture = new Fixture(id => id == 100
            ? Metadata(new { id = 100, art_type = 0, title = "Книга", alternative_version = new { id = 200 } })
            : new HttpResponseMessage(HttpStatusCode.NotFound));

        var editions = await fixture.Resolve();

        Assert.True(Assert.Single(editions).IsOriginal);
        Assert.Contains("404", Assert.Single(fixture.Logger.Warnings));
        Assert.Equal(new[] { 100L, 200L }, fixture.RequestedIds);
    }

    [Theory]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(429, false)]
    [InlineData(404, false)]
    [InlineData(401, true)]
    [InlineData(403, true)]
    [InlineData(429, true)]
    public async Task HttpFailuresKeepTheirStatusAndNeverFallBackToContent(int status, bool linked)
    {
        using var fixture = new Fixture(id => linked && id == 100
            ? Metadata(new { id = 100, art_type = 0, title = "Книга", alternative_version = new { id = 200 } })
            : new HttpResponseMessage((HttpStatusCode)status));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Resolve());

        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Equal(linked ? new[] { 100L, 200L } : new[] { 100L }, fixture.RequestedIds);
    }

    [Fact]
    public async Task WrongMetadataIdIsRejectedInsteadOfOfferingUnrelatedBook()
    {
        using var fixture = new Fixture(_ => Metadata(Art(999, 0)));

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Resolve());

        Assert.Equal(new[] { 100L }, fixture.RequestedIds);
    }

    [Fact]
    public async Task CancellationBeforeLookupDoesNotSendAnyRequests()
    {
        using var fixture = new Fixture(_ => throw new InvalidOperationException("Запрос не должен отправляться"));
        using var cancellation = new CancellationTokenSource();
        fixture.Config.CancellationToken = cancellation.Token;
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Resolve());

        Assert.Empty(fixture.RequestedIds);
    }

    private static object Art(long id, int type) => new { id, art_type = type, title = "Книга" };
    private static object Person(string role, string name) => new { role, full_name = name };
    private static HttpResponseMessage Metadata(object art) => AfAuditSupport.Json(new { payload = new { data = art } });

    private sealed class Fixture : IDisposable
    {
        public readonly AfAuditSupport.AuditLogger Logger = new();
        public readonly BookGetterConfig Config;
        private readonly LitresGetter _getter;
        public List<long> RequestedIds { get; } = [];

        public Fixture(Func<long, HttpResponseMessage> respond)
        {
            var handler = new AfAuditSupport.Handler(request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("api.litres.ru", request.RequestUri.Host);
                Assert.Equal("https", request.RequestUri.Scheme);
                Assert.Empty(request.RequestUri.Query);
                Assert.False(request.Headers.Contains("Session-Id"));
                Assert.False(request.Headers.Contains("Authorization"));
                Assert.Equal("1", Assert.Single(request.Headers.GetValues("app-id")));
                const string prefix = "/foundation/api/arts/";
                Assert.StartsWith(prefix, request.RequestUri.AbsolutePath);
                // /files/grouped, /persons, обложки, авторизация и содержимое сюда не пройдут.
                Assert.True(long.TryParse(request.RequestUri.AbsolutePath[prefix.Length..], out var id));
                RequestedIds.Add(id);
                return respond(id);
            });
            Config = AfAuditSupport.Config(handler, new Options { AuthCachePath = "", Additional = true }, Logger);
            _getter = new LitresGetter(Config);
        }

        public async Task<IReadOnlyList<BookEdition>> Resolve(string url = "https://www.litres.ru/100")
        {
            await _getter.Init();
            return await ((IBookEditionProvider)_getter).GetEditionsAsync(new Uri(url));
        }

        public void Dispose()
        {
            _getter.Dispose();
            Config.Dispose();
        }
    }
}
