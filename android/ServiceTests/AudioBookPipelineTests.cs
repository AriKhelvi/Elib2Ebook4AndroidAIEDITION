using System.IO.Compression;
using System.Reflection;
using E2E.Droid.Services;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;
using Microsoft.Extensions.Logging.Abstractions;

namespace ServiceTests;

public sealed class AudioBookPipelineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "e2e-audio-pipeline-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("https://www.litres.ru/audiobook/author/title-123/")]
    [InlineData("https://www.litres.ru/123")]
    public async Task AudioIsBuiltAsZipWithoutAdditionalTextOrImagesSettings(string url)
    {
        var types = typeof(GetterResolver).GetField("_getterTypes", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = types.GetValue(null);
        types.SetValue(null, new[] { typeof(AudioPipelineFixtureGetter) });
        try
        {
            var options = new Options
            {
                Url = [url], Format = ["fb2", "epub"], Additional = false, AdditionalTypes = [], NoImage = true,
                Timeout = 30, BookNamePattern = "audio", SavePath = Path.Combine(_root, "out"), TempPath = Path.Combine(_root, "tmp")
            };
            var result = await BookPipeline.RunAsync(options, NullLogger.Instance, null, CancellationToken.None);
            Assert.True(result.Info.IsAudio);
            Assert.Equal(2, result.Info.AudioTracks);
            Assert.Equal(0, result.Info.Chapters);
            Assert.Equal(new[] { FormatSupport.AudioZip }, options.Format);
            Assert.False(options.Additional);
            var path = Assert.Single(result.Files);
            Assert.Equal("audio.zip", Path.GetFileName(path));
            using var zip = ZipFile.OpenRead(path);
            Assert.Equal(new[] { "001 - Часть 1.mp3", "002 - Часть 2.mp3", "metadata.json" }, zip.Entries.Select(entry => entry.FullName));
            Assert.True(new SavedFile { Name = Path.GetFileName(path) }.IsBook);
            Assert.False(new SavedFile { Name = "attachment.zip", Folder = "Additional" }.IsBook);
        }
        finally { types.SetValue(null, previous); }
    }

    [Fact]
    public void EmptyPrimaryAudioCannotPassTextValidationOrProduceEmptyArchive()
    {
        using var book = new Book(new Uri("https://www.litres.ru/123")) { ContentKind = BookContentKind.Audio };
        var error = Assert.Throws<InvalidOperationException>(() => BookPipeline.CheckDownloadedContent(book, NullLogger.Instance));
        Assert.Contains("аудиотрека", error.Message);
    }

    [Fact]
    public void HistoryKeepsRuntimeAudioClassificationForNumericUrl()
    {
        FileSystem.AppDataDirectory = Path.Combine(_root, "data");
        FileSystem.CacheDirectory = Path.Combine(_root, "cache");
        var manager = new DownloadManager(null, null, null, null, null);
        var record = new BookRecord { Url = "https://www.litres.ru/123", Formats = ["epub"] };
        var info = new BookInfo(record.Url, "Книга", "Автор", null, [], null, null, null, null, 0, null, null)
            { IsAudio = true, AudioTracks = 12 };
        typeof(DownloadManager).GetMethod("FillRecord", BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(BookRecord), typeof(BookInfo)])!.Invoke(manager, [record, info]);
        Assert.True(record.IsAudio);
        Assert.Equal(12, record.AudioTracks);
        Assert.Equal(new[] { FormatSupport.AudioZip }, record.Formats);
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}

public sealed class AudioPipelineFixtureGetter(BookGetterConfig config) : GetterBase(config)
{
    protected override Uri SystemUrl => new("https://www.litres.ru/");
    public override Task Init() => Task.CompletedTask;
    public override async Task<Book> Get(Uri url)
    {
        Assert.False(Config.Options.Additional);
        var book = new Book(url) { Title = "Аудиокнига", Author = new Author("Автор"), ContentKind = BookContentKind.Audio };
        for (var i = 1; i <= 2; i++)
        {
            var file = await TempFile.Create(null, Config.TempFolder.Path, $"track{i}.mp3", new byte[] { 73, 68, 51, 4, 0, 0, 0, 0, 0, 0, 255, 251, 144, 0 });
            book.AudioTracks.Add(new AudioTrack(i, $"Часть {i}", file));
        }
        return book;
    }
}
