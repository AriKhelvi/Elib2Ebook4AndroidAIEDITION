using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using System.Xml.Linq;
using E2E.Droid.Services;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.Litnet.Getters;

namespace ServiceTests;

/// <summary>Настоящие Litnet ZIP-парсер, конвейер и сборщики; HTTP-ответы полностью искусственные.</summary>
public sealed class LitnetIllustrationChapterTests
{
    private const string Image = "<img src='https://publiccdn.litnet.com/illustration.png'>";
    private const string Text = "Текст после иллюстрации остаётся в книге.";
    private const string FinalText = "Полный текст заключительного раздела.";

    [Fact]
    public async Task DisabledIllustrationsExcludeOnlyImageOnlyChaptersAndBuildBothFormats()
    {
        using var fixture = new Fixture([Image, "<p>" + Image + "</p>", "<p>" + Text + Image + "</p>", "<p>" + FinalText + "</p>"]);

        var result = await fixture.RunAsync(noImage: true);

        Assert.Equal(0, fixture.ImageRequests);
        Assert.Equal(2, result.Info.Chapters);
        Assert.Equal(2, fixture.Lines.Count(line => line.Contains("только иллюстрации") && line.Contains("отключены")));
        Assert.Empty(fixture.Warnings);
        AssertArtifacts(result, ["Раздел 3", "Раздел 4"], [Text, FinalText]);
        Assert.DoesNotContain("Раздел 1", ReadBookText(result));
        Assert.DoesNotContain("Раздел 2", ReadBookText(result));
    }

    [Theory]
    [InlineData("<img src='https://publiccdn.litnet.com/illustration.png'>")]
    [InlineData("<p><img src='https://publiccdn.litnet.com/illustration.png'></p>")]
    public async Task OnlyIllustrationsWithImagesDisabledFailWithoutOutput(string html)
    {
        using var fixture = new Fixture([html]);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.RunAsync(noImage: true));

        Assert.Contains("только иллюстрации", error.Message);
        Assert.Contains("отключены", error.Message);
        Assert.Equal(0, fixture.ImageRequests);
        fixture.AssertNoOutput();
    }

    [Fact]
    public async Task EnabledImagesKeepIllustrationChaptersInBothFormats()
    {
        using var fixture = new Fixture([Image, "<p>" + Image + "</p>", "<p>" + Text + Image + "</p>", "<p>" + FinalText + "</p>"]);

        var result = await fixture.RunAsync(noImage: false);

        Assert.Equal(3, fixture.ImageRequests);
        Assert.Equal(4, result.Info.Chapters);
        AssertArtifacts(result, ["Раздел 1", "Раздел 2", "Раздел 3", "Раздел 4"], [Text, FinalText]);
        var fb2 = XDocument.Load(result.Files.Single(path => path.EndsWith(".fb2")));
        XNamespace fb = "http://www.gribuser.ru/xml/fictionbook/2.0";
        Assert.Equal(3, fb2.Descendants(fb + "binary").Count());
        using var epub = ZipFile.OpenRead(result.Files.Single(path => path.EndsWith(".epub")));
        Assert.Equal(3, epub.Entries.Count(entry => entry.Name.EndsWith(".png", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("<img src='https://publiccdn.litnet.com/illustration.png'>")]
    [InlineData("<p><img src='https://publiccdn.litnet.com/illustration.png'></p>")]
    public async Task FailedEnabledImageOnlyChapterStillFailsWithoutOutput(string html)
    {
        using var fixture = new Fixture(["<p>" + Text + "</p>", html]) { ImageStatus = HttpStatusCode.Forbidden };

        await Assert.ThrowsAnyAsync<Exception>(() => fixture.RunAsync(noImage: false));

        Assert.True(fixture.ImageRequests > 0);
        fixture.AssertNoOutput();
    }

    [Fact]
    public async Task FailedOptionalImageDoesNotDiscardAvailableChapterText()
    {
        using var fixture = new Fixture(["<p>" + Text + Image + "</p>", "<p>" + FinalText + "</p>"])
            { ImageStatus = HttpStatusCode.Forbidden };

        var result = await fixture.RunAsync(noImage: false);

        Assert.True(fixture.ImageRequests > 0);
        Assert.NotEmpty(fixture.Warnings);
        AssertArtifacts(result, ["Раздел 1", "Раздел 2"], [Text, FinalText]);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[\"<p><br></p>\"]")]
    public async Task EmptyServerChapterIsNotAnIntentionallyDisabledIllustration(string json)
    {
        using var fixture = new Fixture(["<p>" + Text + "</p>", Image]) { BrokenChapterJson = json };

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.RunAsync(noImage: true));

        Assert.Equal(0, fixture.ImageRequests);
        fixture.AssertNoOutput();
    }

    [Fact]
    public async Task MissingArchiveEntryIsNeverSilentlySkipped()
    {
        using var fixture = new Fixture(["<p>" + Text + "</p>", Image]) { OmitLastEntry = true };

        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => fixture.RunAsync(noImage: true));
        Assert.Equal("LitnetIncompleteChapterArchiveException", error.GetType().Name);

        Assert.Equal(0, fixture.ImageRequests);
        fixture.AssertNoOutput();
    }

    private static void AssertArtifacts(BookJobResult result, string[] titles, string[] texts)
    {
        Assert.Equal(new[] { ".epub", ".fb2" }, result.Files.Select(Path.GetExtension).Order());
        var fb2 = XDocument.Load(result.Files.Single(path => path.EndsWith(".fb2")));
        XNamespace fb = "http://www.gribuser.ru/xml/fictionbook/2.0";
        var sections = Assert.Single(fb2.Root!.Elements(fb + "body")).Elements(fb + "section").ToArray();
        Assert.Equal(titles, sections.Select(section => section.Element(fb + "title")!.Value));
        using var epub = ZipFile.OpenRead(result.Files.Single(path => path.EndsWith(".epub")));
        var pages = epub.Entries.Where(entry => entry.Name.StartsWith("chapter-", StringComparison.Ordinal)
            && entry.Name.EndsWith(".html", StringComparison.Ordinal)).ToArray();
        Assert.Equal(titles.Length, pages.Length);
        for (var i = 0; i < titles.Length; i++)
        {
            using var stream = pages.Single(entry => entry.Name == $"chapter-{i + 1}.html").Open();
            Assert.Contains(titles[i], XDocument.Load(stream).Root!.Value);
        }
        var combined = ReadBookText(result);
        foreach (var text in texts) Assert.Contains(text, combined);
    }

    private static string ReadBookText(BookJobResult result)
    {
        var text = new StringBuilder(File.ReadAllText(result.Files.Single(path => path.EndsWith(".fb2"))));
        using var epub = ZipFile.OpenRead(result.Files.Single(path => path.EndsWith(".epub")));
        foreach (var entry in epub.Entries.Where(entry => entry.Name.EndsWith(".html") || entry.Name.EndsWith(".ncx")))
        {
            using var reader = new StreamReader(entry.Open());
            text.Append(reader.ReadToEnd());
        }
        return text.ToString();
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly FieldInfo Types = typeof(GetterResolver).GetField("_getterTypes", BindingFlags.Static | BindingFlags.NonPublic)!;
        private static readonly FieldInfo Probes = typeof(GetterResolver).GetField("_probes", BindingFlags.Static | BindingFlags.NonPublic)!;
        private readonly object _previousTypes = Types.GetValue(null);
        private readonly object _previousProbes = Probes.GetValue(null);
        private readonly string _root = Path.Combine(Path.GetTempPath(), "e2e-litnet-illustrations-" + Guid.NewGuid().ToString("N"));
        private readonly string[] _chapters;
        internal List<string> Lines { get; } = [];
        internal List<string> Warnings { get; } = [];
        internal int ImageRequests;
        internal bool OmitLastEntry { get; init; }
        internal string BrokenChapterJson { get; init; }
        internal HttpStatusCode ImageStatus { get; init; } = HttpStatusCode.OK;
        internal string OutputDirectory => Path.Combine(_root, "out");

        internal Fixture(string[] chapters)
        {
            _chapters = chapters;
            Types.SetValue(null, new[] { typeof(LitnetGetter) });
            Probes.SetValue(null, null);
        }

        internal Task<BookJobResult> RunAsync(bool noImage)
        {
            var options = new Options
            {
                Url = ["https://litnet.com/ru/book/test-b123"], Format = ["fb2", "epub"], Timeout = 30, DelayMode = 1,
                NoImage = noImage, Additional = false, AuthCachePath = "", BookNamePattern = "synthetic-litnet",
                SavePath = OutputDirectory, TempPath = Path.Combine(_root, "tmp")
            };
            return BookPipeline.RunAsync(options, new CallbackLogger(Lines.Add, Warnings.Add), null, CancellationToken.None,
                mirrorSelectionCaptured: true, configureGetter: (getter, config) =>
                {
                    Assert.IsType<LitnetGetter>(getter);
                    config.Client.Dispose();
                    var client = new HttpClient(new ResponseHandler(this));
                    typeof(BookGetterConfig).GetProperty(nameof(BookGetterConfig.Client))!.SetValue(config, client);
                    // Ни основной запрос, ни необязательные иллюстрации не должны выйти в настоящую сеть.
                    var optional = typeof(BookGetterConfig).GetField("_optionalImageClient", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    ((HttpClient)optional.GetValue(config))?.Dispose();
                    optional.SetValue(config, client);
                });
        }

        private HttpResponseMessage Respond(HttpRequestMessage request)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var path = request.RequestUri!.AbsolutePath;
            HttpResponseMessage response;
            if (path == "/v1/registration/registration-by-device") response = Json(new { token = "synthetic-session" });
            else if (path == "/v1/book/get/123") response = Json(new { title = "Синтетическая книга", author_name = "Автор",
                url = "https://litnet.com/ru/book/test-b123", lang = "ru" });
            else if (path == "/v1/book/contents") response = Json(Enumerable.Range(1, _chapters.Length)
                .Select(id => new { id, title = $"Раздел {id}", access = true }));
            else if (path == "/v1/book/text/get-chapters")
            {
                var ids = HttpUtility.ParseQueryString(request.RequestUri.Query).GetValues("chapter_ids[]")!.Select(int.Parse).ToArray();
                using var buffer = new MemoryStream();
                using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (var id in ids.Reverse())
                    {
                        if (OmitLastEntry && id == _chapters.Length) continue;
                        var json = id == _chapters.Length && BrokenChapterJson != null ? BrokenChapterJson : JsonSerializer.Serialize(new[] { _chapters[id - 1] });
                        using var target = zip.CreateEntry(id + ".gz").Open();
                        target.Write(Encrypt(json));
                    }
                }
                response = new(HttpStatusCode.OK) { Content = new ByteArrayContent(buffer.ToArray()) };
                response.Content.Headers.ContentType = new("application/zip");
            }
            else if (path == "/ru/book/test-b123") response = new(HttpStatusCode.OK) { Content = new StringContent("<html></html>") };
            else if (path == "/illustration.png")
            {
                Interlocked.Increment(ref ImageRequests);
                response = new(ImageStatus) { Content = new ByteArrayContent(Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/ScLbtAAAAABJRU5ErkJggg==")) };
                response.Content.Headers.ContentType = new("image/png");
            }
            else throw new InvalidOperationException("Неожиданный запрос синтетической книги: " + path);
            response.RequestMessage = request;
            return response;
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

        private static byte[] Encrypt(string json)
        {
            using var compressed = new MemoryStream();
            using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
                gzip.Write(Encoding.UTF8.GetBytes(json));
            var plaintext = new byte[16 + compressed.Length];
            compressed.ToArray().CopyTo(plaintext, 16);
            using var aes = Aes.Create();
            // Публичный параметр старого протокола, пользовательских реквизитов в fixture нет.
            aes.Key = Encoding.UTF8.GetBytes((string)typeof(LitnetGetterBase)
                .GetField("SECRET", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue());
            return aes.EncryptCbc(plaintext, new byte[16]);
        }

        internal void AssertNoOutput() => Assert.Empty(Directory.GetFiles(OutputDirectory, "*", SearchOption.AllDirectories));

        public void Dispose()
        {
            Types.SetValue(null, _previousTypes);
            Probes.SetValue(null, _previousProbes);
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }

        private sealed class ResponseHandler(Fixture fixture) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            { cancellationToken.ThrowIfCancellationRequested(); return Task.FromResult(fixture.Respond(request)); }
        }
    }
}
