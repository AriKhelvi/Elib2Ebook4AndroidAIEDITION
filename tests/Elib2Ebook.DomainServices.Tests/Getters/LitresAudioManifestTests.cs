using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Elib2Ebook.DomainServices.Builders;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.Litres;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class LitresAudioManifestTests
{
    private static readonly Uri BookUrl = new("https://www.litres.ru/audiobook/test-123/");

    // Структура ответа из обращения 14 декабря. Все четыре группы имеют extension = null.
    [Fact]
    public async Task SubscriptionDownloadsOnlyThe78PartsAndBuildsOneOrderedArchive()
    {
        var parts = Enumerable.Range(1, 78).Select(i => new
        {
            id = 1000 - i, filename = $"{i:D2}.mp3", mime = "audio/mpeg", extension = (string)null
        }).ToArray();
        object[] groups =
        [
            new { file_type = "standard_quality_mp3", files = parts },
            new { file_type = "introductory_fragment_mp3", files = new[] { new { id = 79, filename = "Sample.mp3", mime = "audio/mpeg" } } },
            new { file_type = "zip_with_mp3", files = new[] { new { id = 80, filename = "book.mp3.zip", mime = "application/zip" } } },
            new { file_type = "mobile_version_mp4", files = new[] { new { id = 81, filename = "book.m4b", mime = "audio/m4b" } } }
        ];
        var requests = new List<int>();
        using var config = Config(groups, requests, subscription: true);
        using var getter = new LitresGetter(config);
        await getter.Authorize();
        using var book = await getter.Get(BookUrl);
        Assert.Equal(parts.Select(part => part.id), requests);
        Assert.Equal(78, book.AudioTracks.Count);

        var output = new Options { SavePath = config.TempFolder.Path, BookNamePattern = "ordered" };
        await new AudioZipBuilder(output, config.Logger).Build(book);
        await using var saved = new FileStream(Path.Combine(output.SavePath, "ordered.zip"),
            FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.DeleteOnClose);
        using var archive = new ZipArchive(saved, ZipArchiveMode.Read);
        Assert.Equal(79, archive.Entries.Count);
        for (var i = 0; i < parts.Length; i++)
        {
            var entry = archive.Entries[i];
            Assert.Equal($"{i + 1:D3} - Часть {i + 1}.mp3", entry.FullName);
            using var stream = entry.Open();
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes);
            Assert.Equal(Track(parts[i].id), bytes.ToArray());
        }
        using var metadataStream = archive.GetEntry("metadata.json")!.Open();
        using var metadata = JsonDocument.Parse(metadataStream);
        Assert.Equal(78, metadata.RootElement.GetProperty("tracks").GetArrayLength());
    }

    [Theory]
    [InlineData("standard_quality_mp3")]
    [InlineData("standard_quality_mp3_64kbps")]
    public async Task SinglePartCanFollowSampleAndArchive(string type)
    {
        var requests = new List<int>();
        object[] groups =
        [
            new { file_type = "introductory_fragment_mp3", files = new[] { new { id = 1, extension = "mp3", filename = "001_sampled.mp3" } } },
            new { file_type = "zip_with_mp3", files = new[] { new { id = 80, filename = "book.mp3.zip" } } },
            new { file_type = type, files = new[] { new { id = 42, filename = "Рассказ.MP3", mime = "audio/mpeg" } } }
        ];
        using var config = Config(groups, requests);
        using var getter = new LitresGetter(config);
        await getter.Authorize();
        using var book = await getter.Get(BookUrl);
        Assert.Single(book.AudioTracks);
        Assert.Equal(new[] { 42 }, requests);
    }

    [Fact]
    public async Task MultipleQualitiesDoNotDuplicateTheBook()
    {
        var requests = new List<int>();
        object[] groups =
        [
            new { file_type = "standard_quality_mp3_64kbps", files = new[] { new { id = 3 }, new { id = 4 } } },
            new { file_type = "standard_quality_mp3", files = new[] { new { id = 2 }, new { id = 1 } } }
        ];
        using var config = Config(groups, requests);
        using var getter = new LitresGetter(config);
        await getter.Authorize();
        using var book = await getter.Get(BookUrl);
        Assert.Equal(new[] { 2, 1 }, requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatedGroupMustAgreeOnTheWholePlaylist(bool different)
    {
        var requests = new List<int>();
        object[] groups =
        [
            new { file_type = "standard_quality_mp3", files = new[] { new { id = 11 }, new { id = 22 } } },
            new { file_type = "standard_quality_mp3", files = new[] { new { id = 11 }, new { id = different ? 33 : 22 } } }
        ];
        using var config = Config(groups, requests);
        using var getter = new LitresGetter(config);
        await getter.Authorize();
        if (different)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(BookUrl));
            Assert.Empty(requests);
            return;
        }
        using var book = await getter.Get(BookUrl);
        Assert.Equal(new[] { 11, 22 }, requests);
    }

    [Theory]
    [InlineData("introductory_fragment_mp3", "Sample.mp3", "audio/mpeg")]
    [InlineData("zip_with_mp3", "book.mp3.zip", "application/zip")]
    [InlineData("mobile_version_mp4", "book.m4b", "audio/m4b")]
    [InlineData("unknown_mp3", "book.mp3", "audio/mpeg")]
    [InlineData(null, "Sample.mp3", "audio/mpeg")]
    [InlineData(null, null, null)]
    public async Task NoPrimaryGroupDoesNotTurnAlternativeFilesIntoTheBook(string type, string filename, string mime)
    {
        var requests = new List<int>();
        using var config = Config([new { file_type = type, files = new[] { new { id = 42, filename, mime } } }], requests);
        using var getter = new LitresGetter(config);
        await getter.Authorize();
        await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(BookUrl));
        Assert.Empty(requests);
    }

    [Theory]
    [InlineData("02.zip", "application/zip", null)]
    [InlineData("02.mp3", "application/zip", null)]
    [InlineData("02.mp3", "audio/mpeg", "m4b")]
    public async Task ConflictingPartMetadataRejectsWholeGroupBeforeFirstDownload(string filename, string mime, string extension)
    {
        object[] files = [new { id = 1, filename = "01.mp3" }, new { id = 2, filename, mime, extension }];
        var requests = new List<int>();
        using var config = Config([new { file_type = "standard_quality_mp3", files }], requests);
        using var getter = new LitresGetter(config);
        await getter.Authorize();
        await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(BookUrl));
        Assert.Empty(requests);
    }

    private static byte[] Track(int id) => [.. "ID3"u8, 4, 0, 0, 0, 0, 0, 0, 255, 251, 144, 0, .. BitConverter.GetBytes(id)];

    private static BookGetterConfig Config(object[] groups, List<int> requests, bool subscription = false)
    {
        var handler = new AfAuditSupport.Handler(request =>
        {
            var path = request.RequestUri.AbsolutePath;
            if (path == "/foundation/api/auth/login") return Json(new { sid = "synthetic-session" });
            if (path == "/foundation/api/users/me/detailed") return Json(new { });
            if (path == "/foundation/api/arts/123") return Json(new { id = 123, title = "Книга", art_type = 1 });
            if (path == "/foundation/api/arts/123/files/grouped") return Json(groups);
            if (subscription && path.StartsWith("/pages/download_book_j/")) return new HttpResponseMessage(HttpStatusCode.Forbidden);
            Assert.StartsWith(subscription ? "/pages/download_book_subscr/123/" : "/pages/download_book_j/123/", path);
            var id = int.Parse(Path.GetFileNameWithoutExtension(path));
            requests.Add(id);
            byte[] content = id == 80 ? "PK\u0003\u0004archive content"u8.ToArray() : Track(id);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
        });
        return AfAuditSupport.Config(handler, new Options { Login = "test", Password = "test", AuthCachePath = "" });
    }

    private static HttpResponseMessage Json(object data) => AfAuditSupport.Json(new { payload = new { data } });
}
