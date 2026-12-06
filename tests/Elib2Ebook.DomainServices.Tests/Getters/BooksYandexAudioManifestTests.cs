using System.Net;
using System.Text;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.BooksYandex;
using Elib2Ebook.ExternalServices.BooksYandex.Getters;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class BooksYandexAudioManifestTests
{
    private static readonly byte[] M4a = [0, 0, 0, 24, 102, 116, 121, 112, 77, 52, 65, 32, 0, 0, 0, 0];
    private const string Cookies = "Session_id=private-cookie";
    // Shape текущего /node-api/p/api/v5/audiobooks/.../playlists.json и public VOD HLS от 29.11.2026.
    private const string Variant = "#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-PLAYLIST-TYPE:VOD\n" +
        "#EXT-X-MAP:URI=\"full.m4a?token=private-media\",BYTERANGE=\"8@0\"\n" +
        "#EXTINF:10.0\n#EXT-X-BYTERANGE:8@8\nfull.m4a?token=private-media\n#EXT-X-ENDLIST\n";

    [Fact]
    public async Task CookieAudioFollowsManifestRatherThanGuessingUrlAndRetainsOrderingAndMetadata()
    {
        var files = new List<string>();
        var handler = new AfAuditSupport.Handler(request =>
        {
            if (request.RequestUri.Host == "books.yandex.ru")
            {
                Assert.Equal(Cookies, Assert.Single(request.Headers.GetValues("Cookie")));
                return request.RequestUri.AbsolutePath.EndsWith("playlists.json") ? Playlist("available", secondTrack: true) : Card();
            }
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.False(request.Headers.Contains("auth-token"));
            if (request.RequestUri.AbsolutePath.EndsWith("master.m3u8"))
                return Text("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=100\nlow.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=200\nmain.m3u8\n");
            if (request.RequestUri.AbsolutePath.EndsWith("main.m3u8")) return Text(Variant);
            Assert.EndsWith("full.m4a", request.RequestUri.AbsolutePath);
            Assert.Equal("?token=private-media", request.RequestUri.Query);
            files.Add(request.RequestUri.AbsolutePath);
            return Bytes(M4a);
        });
        using var config = AfAuditSupport.Config(handler, CookieOptions());
        using var getter = new BooksYandexBooksGetter(config);
        await getter.Authorize();
        using var book = await getter.Get(new Uri("https://books.yandex.ru/audiobooks/novoe-imya-book"));
        Assert.Equal(new[] { "/1/full.m4a", "/2/full.m4a" }, files);
        Assert.Equal(new[] { 1, 2 }, book.AudioTracks.Select(track => track.Number));
        Assert.Equal(new double?[] { 10, 20 }, book.AudioTracks.Select(track => track.DurationSeconds));
        Assert.Equal("Автор", book.Author.Name);
        Assert.Equal(new[] { "Чтец" }, book.Narrators);
        Assert.Equal(30, book.AudioDurationSeconds);
        Assert.Empty(book.AdditionalFiles.Collection);
        Assert.Equal(8, handler.Calls); // metadata, playlist и ровно master/variant/file для каждого трека.
    }

    [Theory]
    [InlineData("partial-available")]
    [InlineData("unavailable")]
    [InlineData("unknown")]
    public async Task PartialOrUnknownAccessStopsBeforeAnyMediaRequest(string availability)
    {
        var handler = new AfAuditSupport.Handler(request => request.RequestUri.AbsolutePath.EndsWith("playlists.json") ? Playlist(availability) : Card());
        using var config = AfAuditSupport.Config(handler, CookieOptions());
        using var getter = new BooksYandexBooksGetter(config);
        await getter.Authorize();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri("https://books.yandex.ru/audiobooks/book")));
        Assert.Contains("не все аудиотреки", error.Message);
        Assert.Equal(2, handler.Calls);
        Assert.Empty(Directory.GetFiles(config.TempFolder.Path));
    }

    [Theory]
    [InlineData("encrypted")]
    [InlineData("master-session-key")]
    [InlineData("duplicate-attribute")]
    [InlineData("live")]
    [InlineData("gap")]
    [InlineData("different-file")]
    [InlineData("discontinuity")]
    [InlineData("html")]
    [InlineData("duplicate-number")]
    [InlineData("oversized")]
    public async Task IncompleteOrUnsupportedManifestNeverDownloadsMedia(string problem)
    {
        var manifest = problem switch
        {
            "encrypted" => Variant + "#EXT-X-KEY:METHOD=AES-128,URI=\"key\"\n",
            "master-session-key" => "#EXTM3U\n#EXT-X-SESSION-KEY:METHOD=AES-128,URI=\"secret-key\"\n#EXT-X-STREAM-INF:BANDWIDTH=200\nmain.m3u8\n",
            "duplicate-attribute" => Variant.Replace("BYTERANGE=\"8@0\"", "BYTERANGE=\"8@0\",BYTERANGE=\"8@0\""),
            "live" => Variant.Replace("#EXT-X-ENDLIST", ""),
            "gap" => Variant.Replace("8@8", "8@9"),
            "different-file" => Variant.Replace("\nfull.m4a?token=private-media", "\nother.m4a"),
            "discontinuity" => Variant + "#EXT-X-DISCONTINUITY\n",
            "html" => "<html>private-server-content</html>",
            "oversized" => "#EXTM3U\n" + new string('x', 1024 * 1024),
            _ => Variant
        };
        var handler = new AfAuditSupport.Handler(request =>
        {
            Assert.False(request.RequestUri.AbsolutePath.EndsWith(".m4a"));
            if (request.RequestUri.AbsolutePath.EndsWith("playlists.json")) return problem == "duplicate-number"
                ? AfAuditSupport.Json(new { tracks = new[] { Track(1, "available"), Track(1, "available") } }) : Playlist("available");
            if (request.RequestUri.Host == "books.yandex.ru") return Card();
            Assert.False(request.Headers.Contains("Cookie"));
            return Text(manifest);
        });
        using var config = AfAuditSupport.Config(handler, CookieOptions());
        using var getter = new BooksYandexBooksGetter(config);
        await getter.Authorize();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri("https://books.yandex.ru/audiobooks/book")));
        Assert.DoesNotContain("private", error.ToString());
        Assert.Empty(Directory.GetFiles(config.TempFolder.Path));
        Assert.Equal(problem == "duplicate-number" ? 2 : 3, handler.Calls);
    }

    [Fact]
    public async Task ManifestBodyStallTimesOutWithoutMediaOrSecretInException()
    {
        var handler = new AfAuditSupport.Handler(request =>
            request.RequestUri.Host == "books.yandex.ru"
                ? request.RequestUri.AbsolutePath.EndsWith("playlists.json") ? Playlist("available") : Card()
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledManifestStream()) });
        using var config = AfAuditSupport.Config(handler, CookieOptions());
        config.Client.Timeout = TimeSpan.FromMilliseconds(50);
        using var getter = new BooksYandexBooksGetter(config);
        await getter.Authorize();
        var error = await Assert.ThrowsAsync<TimeoutException>(() => getter.Get(new Uri("https://books.yandex.ru/audiobooks/book")).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.DoesNotContain("private", error.ToString());
        Assert.Equal(3, handler.Calls);
        Assert.Empty(Directory.GetFiles(config.TempFolder.Path));
    }

    [Fact]
    public async Task FileShorterThanCompleteManifestIsDeletedAndNoArchiveIsProduced()
    {
        var handler = new AfAuditSupport.Handler(request => request.RequestUri.AbsolutePath switch
        {
            "/node-api/p/api/v5/audiobooks/book" => Card(),
            "/node-api/p/api/v5/audiobooks/book/playlists.json" => Playlist("available"),
            "/1/master.m3u8" => Text(Variant.Replace("8@8", "16@8")),
            _ => Bytes(M4a)
        });
        using var config = AfAuditSupport.Config(handler, CookieOptions());
        using var getter = new BooksYandexBooksGetter(config);
        await getter.Authorize();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri("https://books.yandex.ru/audiobooks/book")));
        Assert.Contains("Размер аудиотрека", error.Message);
        Assert.Empty(Directory.GetFiles(config.TempFolder.Path));
    }

    private static Options CookieOptions() => new() { SiteSession = new SiteAuthSession(BooksYandexSession.Kind, Cookies, "books.yandex.ru") };
    private static HttpResponseMessage Card() => AfAuditSupport.Json(new { audiobook = new { uuid = "book", title = "Книга", duration = 30,
        authors = new[] { new { name = "Автор" } }, narrators = new[] { new { name = "Чтец" } } } });
    private static object Track(int number, string availability) => new { number, availability, duration = new { seconds = number * 10 },
        url = new { m3u8 = $"https://audio.example/{number}/master.m3u8" } };
    private static HttpResponseMessage Playlist(string availability, bool secondTrack = false) =>
        AfAuditSupport.Json(new { tracks = secondTrack ? new[] { Track(2, availability), Track(1, availability) } : [Track(1, availability)] });
    private static HttpResponseMessage Text(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/vnd.apple.mpegurl") };
    private static HttpResponseMessage Bytes(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private sealed class StalledManifestStream() : MemoryStream(Encoding.UTF8.GetBytes("#EXTM3U\n"))
    {
        public override bool CanSeek => false;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length) return Read(buffer.Span);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
