using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Builders;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Misc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elib2Ebook.DomainServices.Tests.Logic.Builders;

public sealed class AudioZipBuilderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "audio-zip-tests-" + Guid.NewGuid().ToString("N"));
    private static readonly byte[] Mp3 = [73, 68, 51, 4, 0, 0, 0, 0, 0, 0, 255, 251, 144, 0, 1, 2, 3];
    private string Archive => Path.Combine(_root, "audio.zip");
    private Options Options => new() { SavePath = _root, BookNamePattern = "audio" };

    [Fact]
    public async Task StalledAudioBodyTimesOutAndDeletesPartialTrack()
    {
        Directory.CreateDirectory(_root);
        using var stream = new WaitingAudioStream();
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        await Assert.ThrowsAsync<TimeoutException>(() => AudioFiles.SaveAsync(response, _root, "track.mp3",
            readTimeout: TimeSpan.FromMilliseconds(50)).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task ProgressResetsAudioTimeoutEvenWhenWholeTrackTakesLonger()
    {
        Directory.CreateDirectory(_root);
        using var stream = new SlowAudioStream();
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        using var file = await AudioFiles.SaveAsync(response, _root, "track.mp3", readTimeout: TimeSpan.FromMilliseconds(200));
        Assert.Equal(Mp3, System.IO.File.ReadAllBytes(file.FilePath));
    }

    [Fact]
    public async Task ZipContainsEveryTrackInNumericOrderWithSafeNamesCoverAndMetadata()
    {
        using var book = await Book();
        book.AudioTracks = [new(2, "../Глава: вторая", book.AudioTracks[0].File), new(1, "Глава: первая", await File("second.mp3")) { DurationSeconds = 12.5 }];
        book.Narrators = ["Чтец"];
        book.AudioDurationSeconds = 25;
        book.Cover = await TempFile.Create(null, _root, "cover.jpg", new byte[] { 1, 2, 3 });
        await new AudioZipBuilder(Options, NullLogger.Instance).Build(book);

        using var zip = ZipFile.OpenRead(Archive);
        Assert.Equal(new[] { "001 - Глава_ первая.mp3", "002 - _Глава_ вторая.mp3", "cover.jpg", "metadata.json" }, zip.Entries.Select(e => e.FullName));
        foreach (var entry in zip.Entries.Take(2))
        {
            await using var stream = entry.Open();
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes);
            Assert.Equal(Mp3, bytes.ToArray());
        }
        using var metadataStream = zip.GetEntry("metadata.json")!.Open();
        using var metadata = JsonDocument.Parse(metadataStream);
        Assert.Equal("Книга", metadata.RootElement.GetProperty("title").GetString());
        Assert.Equal(2, metadata.RootElement.GetProperty("tracks").GetArrayLength());
        Assert.Equal("Чтец", metadata.RootElement.GetProperty("narrators")[0].GetString());
        Assert.Equal(25, metadata.RootElement.GetProperty("durationSeconds").GetDouble());
        Assert.Equal(12.5, metadata.RootElement.GetProperty("tracks")[0].GetProperty("durationSeconds").GetDouble());
        Assert.DoesNotContain("secret", metadata.RootElement.ToString());
    }

    [Fact]
    public async Task InsufficientKnownSpaceStopsBeforeTrackFileIsCreated()
    {
        Directory.CreateDirectory(_root);
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Mp3) };
        response.Content.Headers.ContentLength = long.MaxValue;
        var error = await Assert.ThrowsAsync<IOException>(() => AudioFiles.SaveAsync(response, _root, "large.mp3"));
        Assert.Contains("Недостаточно свободного места", error.Message);
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("html")]
    [InlineData("gap")]
    public async Task InvalidOrMissingTrackNeverReplacesExistingArchive(string failure)
    {
        using var book = await Book();
        await System.IO.File.WriteAllTextAsync(Archive, "готовый архив");
        switch (failure)
        {
            case "missing": book.AudioTracks[0].File.Dispose(); break;
            case "empty": await System.IO.File.WriteAllBytesAsync(book.AudioTracks[0].File.FilePath, []); break;
            case "html": await System.IO.File.WriteAllTextAsync(book.AudioTracks[0].File.FilePath, "<html>Войдите в аккаунт</html>"); break;
            case "gap": book.AudioTracks = [book.AudioTracks[0] with { Number = 2 }]; break;
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => new AudioZipBuilder(Options, NullLogger.Instance).Build(book));
        Assert.Equal("готовый архив", await System.IO.File.ReadAllTextAsync(Archive));
        Assert.Empty(Directory.GetFiles(_root, "*.partial"));
    }

    [Fact]
    public async Task CancellationDuringArchiveAssemblyKeepsPreviousArchiveAndRemovesPartial()
    {
        using var book = await Book();
        await System.IO.File.WriteAllTextAsync(Archive, "старый архив");
        using var cancellation = new CancellationTokenSource();
        var logger = new CancelLogger(cancellation);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new AudioZipBuilder(Options, logger, cancellation.Token).Build(book));
        Assert.Equal("старый архив", await System.IO.File.ReadAllTextAsync(Archive));
        Assert.Empty(Directory.GetFiles(_root, "*.partial"));
    }

    [Theory]
    [InlineData("application/json", false)]
    [InlineData("audio/mpeg", true)]
    public async Task HttpErrorBodyOrTruncatedTrackCannotBeSaved(string mime, bool truncated)
    {
        Directory.CreateDirectory(_root);
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Mp3) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        if (truncated) response.Content.Headers.ContentLength = Mp3.Length + 99;
        await Assert.ThrowsAsync<InvalidOperationException>(() => AudioFiles.SaveAsync(response, _root, "track.mp3"));
        Assert.False(System.IO.File.Exists(Path.Combine(_root, "track.mp3")));
    }

    [Fact]
    public async Task Zip64IsUsedWhenTrackAndMetadataCountExceedsClassicZipLimit()
    {
        using var book = await Book();
        var file = book.AudioTracks[0].File;
        book.AudioTracks = Enumerable.Range(1, 65535).Select(i => new AudioTrack(i, "Часть", file)).ToList();
        await new AudioZipBuilder(Options, NullLogger.Instance).Build(book);
        using var zip = ZipFile.OpenRead(Archive);
        Assert.Equal(65536, zip.Entries.Count);
        Assert.Equal("65535 - Часть.mp3", zip.Entries[^2].FullName);
        // ZIP64 locator предшествует обычной записи конца каталога.
        await using var stream = System.IO.File.OpenRead(Archive);
        stream.Seek(-42, SeekOrigin.End);
        var signature = new byte[4];
        await stream.ReadExactlyAsync(signature);
        Assert.Equal(new byte[] { 0x50, 0x4b, 0x06, 0x07 }, signature);
    }

    [Fact]
    public async Task CancellationWhileReceivingAudioRemovesIncompleteTrack()
    {
        Directory.CreateDirectory(_root);
        using var cancellation = new CancellationTokenSource();
        using var body = new WaitingAudioStream();
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
        var download = AudioFiles.SaveAsync(response, _root, "track.mp3", cancellation.Token);
        await body.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(System.IO.File.Exists(Path.Combine(_root, "track.mp3")));
    }

    [Fact]
    public async Task PartialHttpResponseIsNotMistakenForCompleteAudioTrack()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(Mp3) };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, Mp3.Length - 1, 1000);
        await Assert.ThrowsAsync<InvalidOperationException>(() => AudioFiles.SaveAsync(response, _root, "track.mp3"));
        Assert.False(System.IO.File.Exists(Path.Combine(_root, "track.mp3")));
    }

    private async Task<Book> Book() => new(new Uri("https://books.yandex.ru/audiobooks/test?token=secret"))
    {
        Title = "Книга", Author = new Author("Автор"), Annotation = "Описание", ContentKind = BookContentKind.Audio,
        AudioTracks = [new AudioTrack(1, "Первая", await File("track.mp3"))]
    };

    private Task<TempFile> File(string name)
    {
        Directory.CreateDirectory(_root);
        return TempFile.Create(new Uri("https://audio.example/track?token=secret"), _root, name, Mp3);
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private sealed class CancelLogger(CancellationTokenSource cancellation) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state,
            Exception exception, Func<TState, Exception, string> formatter)
        {
            if (formatter(state, exception).StartsWith("Добавляю аудиотрек")) cancellation.Cancel();
        }
    }

    private sealed class WaitingAudioStream : Stream
    {
        private bool _sentHeader;
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentHeader)
            {
                _sentHeader = true;
                Mp3.CopyTo(buffer);
                return Mp3.Length;
            }
            Waiting.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class SlowAudioStream() : MemoryStream(Mp3)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(30, cancellationToken);
            return Read(buffer.Span[..Math.Min(1, buffer.Length)]);
        }
    }
}
