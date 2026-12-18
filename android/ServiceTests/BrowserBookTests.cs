using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using E2E.Droid.Services;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Misc;
using Microsoft.Extensions.Logging.Abstractions;

namespace ServiceTests;

public sealed class BrowserBookTests : IDisposable
{
    private const string Card = "https://book.example/work";
    private const string First = Card + "/1", Second = Card + "/2";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("e2e-browser-");
    private string Output => Path.Combine(_root.FullName, "out");
    public void Dispose() => _root.Delete(true);

    private Task<BookJobResult> Run(FakeWindow window, string format = "fb2", CancellationToken ct = default)
    {
        var options = new Options
        {
            Url = [Card], Format = [format], Timeout = 5, DelayMode = 1,
            BookNamePattern = "browser", SavePath = Output, TempPath = Path.Combine(_root.FullName, "tmp")
        };
        return BookPipeline.RunAsync(options, NullLogger.Instance, null, ct, browser: window);
    }

    private sealed class FakeWindow(params string[] urls) : IBookBrowser, IBookWindow
    {
        public string Contents { get; init; } = JsonSerializer.Serialize(new
        {
            url = Card, title = "Книга", author = "Автор", links = urls.Select(url => new { url, title = "Глава " + url[^1] })
        });
        public List<Uri> Visits { get; } = [];
        public bool Disposed { get; private set; }
        public CancellationToken Closed { get; init; }
        public Func<Uri, string> Read { get; init; } = uri =>
            JsonSerializer.Serialize(new { url = uri.AbsoluteUri, text = $"Абзац {uri.AbsolutePath}\nСледующая строка" });
        public Task<IBookWindow> OpenAsync(Uri address, TimeSpan timeout, RequestPacer pacer, CancellationToken ct)
        {
            Assert.Equal(Card, address.AbsoluteUri);
            return Task.FromResult<IBookWindow>(this);
        }

        public Task<string> ReadChapterAsync(Uri address, int number, int total, CancellationToken ct)
        {
            Assert.Equal(Visits.Count + 1, number);
            Assert.InRange(number, 1, total);
            Visits.Add(address);
            return Task.FromResult(Read(address));
        }

        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    [Theory]
    [InlineData("epub")]
    [InlineData("fb2")]
    [InlineData("txt")]
    public async Task OneConfirmationBuildsWholeBook(string format)
    {
        var window = new FakeWindow(First, First + "#text", Second);
        var result = await Run(window, format);
        Assert.Equal([new Uri(First), new Uri(Second)], window.Visits);
        Assert.True(window.Disposed);
        Assert.Equal("Книга", result.Title);
        Assert.Equal("Автор", result.Author);
        Assert.Equal(2, result.Info.Chapters);
        Assert.Equal("Глава 2", result.Info.LastChapter);
        var path = Assert.Single(result.Files);
        Assert.EndsWith("." + format, path);
        Assert.True(new FileInfo(path).Length > 0);
        if (format == "fb2")
        {
            var xml = XDocument.Load(path);
            Assert.Contains("Абзац /work/1", xml.Root.Value);
            Assert.Contains("Абзац /work/2", xml.Root.Value);
        }
    }

    [Fact]
    public async Task InlineAnchorsNeverNavigateAndKeepParagraphs()
    {
        var window = new FakeWindow
        {
            Contents = JsonSerializer.Serialize(new
            {
                url = Card, title = "Книга", links = new[]
                {
                    new { url = Card + "#a", title = "Введение", text = "Начало.\n\nВторой абзац." },
                    new { url = Card + "#b", title = "Конец", text = "Финал." }
                }
            })
        };
        var result = await Run(window);
        Assert.Empty(window.Visits);
        Assert.Equal(2, result.Info.Chapters);
        var xml = XDocument.Load(Assert.Single(result.Files));
        Assert.Contains(xml.Descendants(), n => n.Name.LocalName == "p" && n.Value == "Второй абзац.");
    }

    [Fact]
    public async Task AcceptsConfirmedArticleOnWwwRedirect()
    {
        var window = new FakeWindow { Contents = """{"url":"https://www.book.example/work/","title":"Рассказ","text":"Рассказ полностью."}""" };
        Assert.Equal(1, (await Run(window)).Info.Chapters);
        Assert.Empty(window.Visits);
    }

    [Theory]
    [InlineData("https://other.example/2")]
    [InlineData("https://user@book.example/2")]
    [InlineData("http://book.example/2")]
    [InlineData("https://book.example:8443/2")]
    [InlineData("https://book.example/chapter/2?access_token=test")]
    [InlineData("https://book.example/logout")]
    [InlineData("https://127.0.0.1/")]
    [InlineData("file:///etc/example")]
    [InlineData("javascript:alert(1)")]
    public async Task InvalidChapterStopsBeforeFirstNavigation(string url)
    {
        var window = new FakeWindow(First, url);
        await Assert.ThrowsAsync<IncompleteBookException>(() => Run(window));
        Assert.Empty(window.Visits);
        Assert.True(window.Disposed);
        Assert.Empty(Directory.EnumerateFiles(Output));
    }

    [Theory]
    [InlineData("https://mangalib.me/ru/manga/example")]
    [InlineData("https://books.yandex.ru/audiobooks/1")]
    [InlineData("https://169.254.169.254/a")]
    [InlineData("https://localhost/")]
    [InlineData("https://intranet.local/")]
    [InlineData("https://example.org/path?%74oken=test")]
    [InlineData("https://example.org/path#access_token=test")]
    [InlineData("https://example.org/path\nhttps://else.example/")]
    public void InvalidStart(string url) => Assert.False(BrowserBook.TryAddress(url, out _));

    [Theory]
    [InlineData("""{"url":"https://book.example/work/2","error":"Закрытая глава"}""")]
    [InlineData("""{"url":"https://book.example/work/2","text":""}""")]
    [InlineData("""{"url":"https://book.example/signin","text":"Вход"}""")]
    [InlineData("""{"url":"https://book.example/work/2","text":"Одинаковый текст"}""")]
    public async Task ChangedMissingOrRepeatedTextCannotProducePartialFile(string response)
    {
        var window = new FakeWindow(First, Second, Card + "/3")
        {
            Read = uri => uri.AbsoluteUri == First ? JsonSerializer.Serialize(new { url = First, text = "Одинаковый текст" }) : response
        };
        await Assert.ThrowsAsync<IncompleteBookException>(() => Run(window));
        Assert.Equal(2, window.Visits.Count);
        Assert.True(window.Disposed);
        Assert.Empty(Directory.EnumerateFiles(Output));
    }

    [Fact]
    public async Task CancellingTheWindowStopsTheJob()
    {
        using var closed = new CancellationTokenSource();
        var window = new FakeWindow(First, Second)
        {
            Closed = closed.Token,
            Read = _ => { closed.Cancel(); throw new OperationCanceledException(); }
        };
        await Assert.ThrowsAsync<BrowserBookCancelledException>(() => Run(window));
        Assert.Single(window.Visits);
        Assert.True(window.Disposed);
        Assert.Empty(Directory.EnumerateFiles(Output));
    }

    [Fact]
    public async Task AccessDeniedDoesNotRetry()
    {
        var window = new FakeWindow(First, Second)
        {
            Read = _ => throw new HttpRequestException("Нет доступа", null, HttpStatusCode.Forbidden)
        };
        Assert.Equal(HttpStatusCode.Forbidden, (await Assert.ThrowsAsync<HttpRequestException>(() => Run(window))).StatusCode);
        Assert.Single(window.Visits);
        Assert.True(window.Disposed);
        Assert.Empty(Directory.EnumerateFiles(Output));
    }

    [Fact]
    public void HistoryReopensBrowserForConfirmation()
    {
        var retry = DownloadRequest.FromHistory(new BookRecord { Url = Card, BrowserMode = true, Formats = ["txt"] }, "epub");
        Assert.True(retry.BrowserMode);
        Assert.Equal("txt", Assert.Single(retry.FormatsFor(Card)));
        Assert.False(DownloadRequest.FromHistory(new BookRecord { Url = Card }, "epub").BrowserMode);
    }
}
