using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using E2E.Droid.Services;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Misc;
using Elib2Ebook.ExternalServices.Litres;

namespace ServiceTests;

/// <summary>Настоящие FB3-парсер, проверка полноты и сборщики на синтетическом ознакомительном фрагменте.</summary>
public sealed class LitresExcerptPipelineTests
{
    [Fact]
    public async Task PublicExcerptWithFourAvailableAndTenClippedChaptersBuildsOnlyAvailableText()
    {
        var sections = Enumerable.Range(1, 14).Select(number => number <= 4
            ? Section(number, $"<p>{Text(number)}</p>")
            : Section(number, "<p>&#160;<clipped/> </p>"));
        using var fixture = new Fixture(string.Concat(sections));

        var result = await fixture.RunAsync();

        Assert.Equal(new[] { Fixture.MetadataPath, Fixture.ExcerptPath }, fixture.Requests);
        AssertArtifacts(result, Enumerable.Range(1, 4).Select(Text).ToArray());
        foreach (var number in Enumerable.Range(5, 10))
            Assert.DoesNotContain(Title(number), ReadBookText(result));
        AssertExplicitExcerptWarning(fixture);
        Assert.DoesNotContain(fixture.Warnings, warning => warning.Contains("Не получен текст главы", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EntirelyClippedExcerptFailsValidationWithoutCreatingEmptyBooks()
    {
        using var fixture = new Fixture(string.Concat(Enumerable.Range(1, 14)
            .Select(number => Section(number, "<p><clipped/></p>"))));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.RunAsync());

        Assert.Contains("Не получено ни одной главы", error.Message);
        Assert.Equal(new[] { Fixture.MetadataPath, Fixture.ExcerptPath }, fixture.Requests);
        AssertExplicitExcerptWarning(fixture);
        Assert.Empty(Directory.GetFiles(fixture.OutputDirectory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task EmptyChapterWithoutClippedMarkerStillRejectsIncompleteBook()
    {
        using var fixture = new Fixture(Section(1, $"<p>{Text(1)}</p>")
            + Section(2, "<p> </p>") + Section(3, "<p><clipped/></p>"));

        var error = await Assert.ThrowsAsync<IncompleteBookException>(() => fixture.RunAsync());

        Assert.Contains("1 из 2", error.Message);
        Assert.Equal(new[] { Fixture.MetadataPath, Fixture.ExcerptPath }, fixture.Requests);
        Assert.Contains(fixture.Warnings, warning => warning.Contains("Не получен текст главы", StringComparison.Ordinal)
            && warning.Contains(Title(2), StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Warnings, warning => warning.Contains("Не получен текст главы", StringComparison.Ordinal)
            && warning.Contains(Title(3), StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(fixture.OutputDirectory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task PartiallyClippedChapterKeepsItsAvailableTextInBothFormats()
    {
        const string partialText = "Доступное начало второй главы синтетического фрагмента.";
        using var fixture = new Fixture(Section(1, $"<p>{Text(1)}</p>")
            + Section(2, $"<p>{partialText}<clipped/></p>") + Section(3, "<clipped/>"));

        var result = await fixture.RunAsync();

        AssertArtifacts(result, [Text(1), partialText]);
        Assert.DoesNotContain(Title(3), ReadBookText(result));
        AssertExplicitExcerptWarning(fixture);
        Assert.Equal(new[] { Fixture.MetadataPath, Fixture.ExcerptPath }, fixture.Requests);
    }

    [Fact]
    public async Task ClippedFb3FromAuthenticatedFullBookRouteStillWarnsThatBookIsNotComplete()
    {
        using var fixture = new Fixture(Section(1, $"<p>{Text(1)}</p>")
            + Section(2, "<p><clipped/></p>"), authenticated: true);

        var result = await fixture.RunAsync();

        AssertArtifacts(result, [Text(1)]);
        AssertExplicitExcerptWarning(fixture);
        Assert.Equal(new[] { Fixture.ProfilePath, Fixture.MetadataPath, Fixture.FullBookPath }, fixture.Requests);
        Assert.DoesNotContain(Fixture.ExcerptPath, fixture.Requests);
        Assert.DoesNotContain(Title(2), ReadBookText(result));
    }

    private static string Title(int number) => $"Раздел {number:00}";
    private static string Text(int number) => $"Синтетическое содержимое доступного раздела номер {number:00}.";
    private static string Section(int number, string content)
        => $"<section><title><p>{Title(number)}</p></title>{content}</section>";

    private static void AssertExplicitExcerptWarning(Fixture fixture)
    {
        // Предупреждение публичного endpoint может присутствовать отдельно; FB3 сообщает о сокращении один раз.
        var warning = Assert.Single(fixture.Warnings.Where(value => value.Contains("не полная книга", StringComparison.Ordinal)));
        Assert.Contains("ознакомительный фрагмент", warning);
    }

    private static void AssertArtifacts(BookJobResult result, string[] expectedTexts)
    {
        Assert.Equal(expectedTexts.Length, result.Info.Chapters);
        Assert.Equal(new[] { ".epub", ".fb2" }, result.Files.Select(Path.GetExtension).Order());
        foreach (var file in result.Files)
        {
            var checks = DiagnosticBookChecks.CheckFile(file, expectedTexts.Length);
            Assert.NotEmpty(checks);
            Assert.All(checks, check => Assert.True(check.Passed, check.Message));
        }

        var fb2 = XDocument.Load(Assert.Single(result.Files, file => Path.GetExtension(file) == ".fb2"));
        XNamespace fb = "http://www.gribuser.ru/xml/fictionbook/2.0";
        var body = Assert.Single(fb2.Root!.Elements(fb + "body"));
        var chapters = body.Elements(fb + "section").ToArray();
        Assert.Equal(expectedTexts.Length, chapters.Length);
        for (var index = 0; index < expectedTexts.Length; index++)
            Assert.Contains(expectedTexts[index], chapters[index].Value);

        using var epub = ZipFile.OpenRead(Assert.Single(result.Files, file => Path.GetExtension(file) == ".epub"));
        var pages = epub.Entries.Where(entry => entry.Name.StartsWith("chapter-", StringComparison.Ordinal)
            && entry.Name.EndsWith(".html", StringComparison.Ordinal)).ToArray();
        Assert.Equal(expectedTexts.Length, pages.Length);
        for (var index = 0; index < expectedTexts.Length; index++)
        {
            var page = Assert.Single(pages, entry => entry.Name == $"chapter-{index + 1}.html");
            using var stream = page.Open();
            Assert.Contains(expectedTexts[index], XDocument.Load(stream).Root!.Value);
        }
        Assert.DoesNotContain("<clipped", ReadBookText(result), StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadBookText(BookJobResult result)
    {
        var text = new StringBuilder(File.ReadAllText(Assert.Single(result.Files, file => Path.GetExtension(file) == ".fb2")));
        using var epub = ZipFile.OpenRead(Assert.Single(result.Files, file => Path.GetExtension(file) == ".epub"));
        foreach (var entry in epub.Entries.Where(entry => entry.Name.EndsWith(".html", StringComparison.Ordinal)
            || entry.Name.EndsWith(".xhtml", StringComparison.Ordinal) || entry.Name.EndsWith(".ncx", StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            text.Append(reader.ReadToEnd());
        }
        return text.ToString();
    }

    private sealed class Fixture : IDisposable
    {
        internal const string MetadataPath = "/foundation/api/arts/123";
        internal const string ExcerptPath = "/pub/t/123.fb3";
        internal const string ProfilePath = "/foundation/api/users/me/detailed";
        internal const string FullBookPath = "/pages/download_book_j";
        private const string SyntheticSession = "synthetic-litres-session";
        private static readonly FieldInfo Types = typeof(GetterResolver).GetField("_getterTypes", BindingFlags.Static | BindingFlags.NonPublic)!;
        private static readonly FieldInfo Probes = typeof(GetterResolver).GetField("_probes", BindingFlags.Static | BindingFlags.NonPublic)!;
        private readonly object _previousTypes = Types.GetValue(null);
        private readonly object _previousProbes = Probes.GetValue(null);
        private readonly string _root = Path.Combine(Path.GetTempPath(), "e2e-litres-excerpt-" + Guid.NewGuid().ToString("N"));
        private readonly byte[] _fb3;
        private readonly bool _authenticated;
        internal string OutputDirectory => Path.Combine(_root, "out");
        internal List<string> Requests { get; } = [];
        internal List<string> Warnings { get; } = [];

        internal Fixture(string sections, bool authenticated = false)
        {
            _authenticated = authenticated;
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            using (var body = zip.CreateEntry("fb3/body.xml").Open())
                body.Write(Encoding.UTF8.GetBytes("<fb3-body><section><title>Синтетическая книга</title>"
                    + sections + "</section></fb3-body>"));
            _fb3 = stream.ToArray();
            Types.SetValue(null, new[] { typeof(LitresGetter) });
            Probes.SetValue(null, null);
        }

        internal Task<BookJobResult> RunAsync()
        {
            var options = new Options
            {
                Url = ["https://www.litres.ru/123"], Format = ["fb2", "epub"], Timeout = 30, DelayMode = 1,
                Additional = false, NoImage = true, AuthCachePath = "", BookNamePattern = "litres-excerpt",
                SavePath = OutputDirectory, TempPath = Path.Combine(_root, "tmp"),
                SiteSession = _authenticated ? new("litres", SyntheticSession, "litres.ru") : null
            };
            return BookPipeline.RunAsync(options, new CallbackLogger(_ => { }, Warnings.Add), null, CancellationToken.None,
                mirrorSelectionCaptured: true, configureGetter: (getter, config) =>
                {
                    Assert.IsType<LitresGetter>(getter);
                    config.Client.Dispose();
                    typeof(BookGetterConfig).GetProperty(nameof(BookGetterConfig.Client))!
                        .SetValue(config, new HttpClient(new ResponseHandler(this)));
                });
        }

        private HttpResponseMessage Respond(HttpRequestMessage request)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add(path);
            if (_authenticated)
                Assert.Equal(SyntheticSession, Assert.Single(request.Headers.GetValues("Session-Id")));
            else Assert.False(request.Headers.Contains("Session-Id"));
            HttpResponseMessage response;
            if (path == MetadataPath)
            {
                Assert.Equal("api.litres.ru", request.RequestUri.Host);
                response = Json(new { payload = new { data = new { id = 123, title = "Синтетическая книга", art_type = 0 } } });
            }
            else if (_authenticated && path == ProfilePath)
            {
                Assert.Equal("api.litres.ru", request.RequestUri.Host);
                response = Json(new { payload = new { data = new { id = 42 } } });
            }
            else
            {
                Assert.Equal(_authenticated ? FullBookPath : ExcerptPath, path);
                Assert.Equal("catalit.litres.ru", request.RequestUri.Host);
                var content = new ByteArrayContent(_fb3);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
                content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = "synthetic.fb3" };
                response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                if (_authenticated) response.Headers.AcceptRanges.Add("bytes");
            }
            response.RequestMessage = request;
            return response;
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };

        public void Dispose()
        {
            Types.SetValue(null, _previousTypes);
            Probes.SetValue(null, _previousProbes);
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }

        private sealed class ResponseHandler(Fixture fixture) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(fixture.Respond(request));
            }
        }
    }
}
