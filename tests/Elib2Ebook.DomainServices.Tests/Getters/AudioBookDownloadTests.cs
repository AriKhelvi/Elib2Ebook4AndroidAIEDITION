using System.Net;
using System.Net.Http.Headers;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.BooksYandex.Getters;
using Elib2Ebook.ExternalServices.Litres;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class AudioBookDownloadTests
{
    private static readonly byte[] M4a = [0, 0, 0, 24, 102, 116, 121, 112, 77, 52, 65, 32, 0, 0, 0, 0];
    private static readonly byte[] Mp3 = [73, 68, 51, 4, 0, 0, 0, 0, 0, 0, 255, 251, 144, 0, 1, 2, 3];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiagnosticAudioGuardStopsAfterMetadataBeforeCoverAndTracks(bool yandex)
    {
        var handler = new AfAuditSupport.Handler(_ => yandex
            ? AfAuditSupport.Json(new { audiobook = new { uuid = "audio", title = "Книга", cover = new { large = "https://cover.example/image.png" } } })
            : AfAuditSupport.Json(new { payload = new { data = new { id = 123, title = "Книга", art_type = 1, cover_url = "https://cover.example/image.png" } } }));
        using var config = AfAuditSupport.Config(handler, new Options { AllowAudioDownload = false });
        using Elib2Ebook.DomainServices.Getters.GetterBase getter = yandex ? new BooksYandexBooksGetter(config) : new LitresGetter(config);
        await Assert.ThrowsAsync<Elib2Ebook.DomainServices.Misc.AudioDownloadNotAllowedException>(() =>
            getter.Get(new Uri(yandex ? "https://books.yandex.ru/audiobooks/audio" : "https://www.litres.ru/123")));
        Assert.Equal(1, handler.Calls);
        Assert.Empty(Directory.GetFiles(config.TempFolder.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task YandexAudioIsIndependentOfAdditionalCheckboxAndDoesNotFetchLinkedText(bool additional)
    {
        var paths = new List<string>();
        var handler = new AfAuditSupport.Handler(request =>
        {
            var path = request.RequestUri.AbsolutePath;
            paths.Add(path);
            return path switch
            {
                "/api/v5/audiobooks/audio" => AfAuditSupport.Json(new { audiobook = new { uuid = "audio", title = "Аудиокнига", linked_book_uuids = new[] { "text" } } }),
                "/api/v5/audiobooks/audio/playlists.json" => Playlist(),
                "/1.m4a" or "/2.m4a" => Audio(M4a),
                _ => throw new InvalidOperationException("Лишний запрос: " + path)
            };
        });
        using var config = AfAuditSupport.Config(handler, new Options { Additional = additional, AdditionalTypes = [AdditionalTypeEnum.Images] });
        using var getter = new BooksYandexBooksGetter(config);
        using var book = await getter.Get(new Uri("https://books.yandex.ru/audiobooks/audio"));

        Assert.Equal(BookContentKind.Audio, book.ContentKind);
        Assert.Empty(book.Chapters);
        Assert.Empty(book.AdditionalFiles.Collection);
        Assert.Equal(new[] { 1, 2 }, book.AudioTracks.Select(t => t.Number));
        Assert.Equal(new[] { "Первая", "Часть 2" }, book.AudioTracks.Select(t => t.Title));
        Assert.Equal(4, paths.Count);
        Assert.All(book.AudioTracks, track => Assert.Equal(M4a, System.IO.File.ReadAllBytes(track.File.FilePath)));
    }

    [Theory]
    [InlineData(403)]
    [InlineData(200)]
    public async Task YandexMissingOrHtmlSecondTrackFailsAndCleansAlreadyDownloadedTrack(int status)
    {
        var handler = new AfAuditSupport.Handler(request => request.RequestUri.AbsolutePath switch
        {
            "/api/v5/audiobooks/audio" => AfAuditSupport.Json(new { audiobook = new { uuid = "audio", title = "Книга" } }),
            "/api/v5/audiobooks/audio/playlists.json" => Playlist(),
            "/1.m4a" => Audio(M4a),
            _ => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("<html>Вход</html>") }
        });
        using var config = AfAuditSupport.Config(handler);
        using var getter = new BooksYandexBooksGetter(config);
        var error = await Record.ExceptionAsync(() => getter.Get(new Uri("https://books.yandex.ru/audiobooks/audio")));
        Assert.NotNull(error);
        Assert.IsType(status == 403 ? typeof(HttpRequestException) : typeof(InvalidOperationException), error);
        Assert.Empty(Directory.GetFiles(config.TempFolder.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LitresAudioGetsAllOrderedTracksWithoutAdditionalAndWithoutFb3(bool additional)
    {
        var paths = new List<string>();
        var handler = new AfAuditSupport.Handler(request =>
        {
            var path = request.RequestUri.AbsolutePath;
            paths.Add(path);
            if (path == "/foundation/api/auth/login") return AfAuditSupport.Json(new { payload = new { data = new { sid = "synthetic-session" } } });
            if (path == "/foundation/api/users/me/detailed") return AfAuditSupport.Json(new { payload = new { data = new { } } });
            if (path == "/foundation/api/arts/123") return AfAuditSupport.Json(new { payload = new { data = new { id = 123, title = "Аудиокнига", art_type = 1 } } });
            if (path == "/foundation/api/arts/123/files/grouped")
                return AfAuditSupport.Json(new { payload = new { data = new[] { new { files = new[] { new { id = 22, extension = "mp3" }, new { id = 11, extension = "mp3" } } } } } });
            Assert.True(path is "/pages/download_book_j/123/22.mp3" or "/pages/download_book_j/123/11.mp3", path);
            return Audio(Mp3); // Accept-Ranges необязателен для проверенного аудиофайла.
        });
        using var config = AfAuditSupport.Config(handler, new Options { Login = "test", Password = "test", AuthCachePath = "", Additional = additional, AdditionalTypes = [AdditionalTypeEnum.Images] });
        using var getter = new LitresGetter(config);
        await getter.Authorize();
        using var book = await getter.Get(new Uri("https://www.litres.ru/123"));

        Assert.Equal(BookContentKind.Audio, book.ContentKind);
        Assert.Equal(2, book.AudioTracks.Count);
        Assert.Empty(book.Chapters);
        Assert.Empty(book.AdditionalFiles.Collection);
        Assert.Equal(new[] { "/pages/download_book_j/123/22.mp3", "/pages/download_book_j/123/11.mp3" }, paths.TakeLast(2));
    }

    [Fact]
    public async Task LitresPrimaryAudioWithoutLoginReportsMissingAccessInsteadOfEmptyTextBook()
    {
        var handler = new AfAuditSupport.Handler(_ => AfAuditSupport.Json(new { payload = new { data = new { id = 123, title = "Книга", art_type = 1 } } }));
        using var config = AfAuditSupport.Config(handler);
        using var getter = new LitresGetter(config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri("https://www.litres.ru/123")));
        Assert.Contains("войдите в аккаунт", error.Message);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(200)]
    public async Task LitresUnavailableOrHtmlTrackRejectsWholeAudioBookAndCleansEarlierTrack(int status)
    {
        var handler = new AfAuditSupport.Handler(request =>
        {
            var path = request.RequestUri.AbsolutePath;
            if (path == "/foundation/api/auth/login") return AfAuditSupport.Json(new { payload = new { data = new { sid = "synthetic-session" } } });
            if (path == "/foundation/api/users/me/detailed") return AfAuditSupport.Json(new { payload = new { data = new { } } });
            if (path == "/foundation/api/arts/123") return AfAuditSupport.Json(new { payload = new { data = new { id = 123, title = "Аудиокнига", art_type = 1 } } });
            if (path == "/foundation/api/arts/123/files/grouped")
                return AfAuditSupport.Json(new { payload = new { data = new[] { new { files = new[] { new { id = 22, extension = "mp3" }, new { id = 11, extension = "mp3" } } } } } });
            if (path.EndsWith("/22.mp3")) return Audio(Mp3);
            Assert.EndsWith("/11.mp3", path);
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("<html>Нет доступа</html>") };
        });
        using var config = AfAuditSupport.Config(handler, new Options { Login = "test", Password = "test", AuthCachePath = "" });
        using var getter = new LitresGetter(config);
        await getter.Authorize();
        await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri("https://www.litres.ru/123")));
        Assert.Empty(Directory.GetFiles(config.TempFolder.Path));
    }

    [Fact]
    public async Task YandexEmptyPlaylistDoesNotSucceedAsEmptyBook()
    {
        var handler = new AfAuditSupport.Handler(request => request.RequestUri.AbsolutePath.EndsWith("playlists.json")
            ? AfAuditSupport.Json(new { tracks = Array.Empty<object>() })
            : AfAuditSupport.Json(new { audiobook = new { uuid = "audio", title = "Книга" } }));
        using var config = AfAuditSupport.Config(handler);
        using var getter = new BooksYandexBooksGetter(config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri("https://books.yandex.ru/audiobooks/audio")));
        Assert.Contains("не вернули аудиотреки", error.Message);
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    public async Task YandexRejectedMetadataDoesNotRequestTextFallback(int status)
    {
        var handler = new AfAuditSupport.Handler(_ => new HttpResponseMessage((HttpStatusCode)status));
        using var config = AfAuditSupport.Config(handler);
        using var getter = new BooksYandexBooksGetter(config);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => getter.Get(new Uri("https://books.yandex.ru/audiobooks/audio")));
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task YandexLegacySerialCanStillResolveItsTextMetadataThroughBooks()
    {
        var handler = new AfAuditSupport.Handler(request => request.RequestUri.AbsolutePath == "/api/v5/serials/serial"
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : AfAuditSupport.Json(new { book = new { uuid = "serial", title = "Сериал", source_type = "serial" } }));
        using var config = AfAuditSupport.Config(handler, new Options { NoChapters = true });
        using var getter = new BooksYandexBooksGetter(config);
        using var book = await getter.Get(new Uri("https://books.yandex.ru/serials/serial"));
        Assert.Equal("Сериал", book.Title);
        Assert.Equal(BookContentKind.Text, book.ContentKind);
        Assert.Equal(2, handler.Calls);
    }

    private static HttpResponseMessage Playlist() => AfAuditSupport.Json(new { tracks = new object[]
    {
        new { title = "Первая", offline = new { max_bit_rate = new { url = "https://cdn.example/1.m4a?signature=test" } } },
        new { offline = new { max_bit_rate = new { url = "https://cdn.example/2.m4a" } } }
    } });

    private static HttpResponseMessage Audio(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }
}
