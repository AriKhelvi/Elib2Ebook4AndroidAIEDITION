using System.IO.Compression;
using System.Text;
using E2E.Droid.Services;

namespace E2E.Droid.ServiceTests;

public sealed class DiagnosticBookChecksTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "diagnostic-formats-" + Guid.NewGuid().ToString("N"));

    public DiagnosticBookChecksTests() => Directory.CreateDirectory(_directory);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualBuildersPassOfflineUnicodeAndImageCheck(bool simpleEpub)
    {
        var result = await DiagnosticBookChecks.RunSelfTestAsync(_directory, CancellationToken.None, simpleEpub);
        Assert.NotEmpty(result);
        Assert.All(result, check => Assert.True(check.Passed, check.Message));
        Assert.Equal(2, result.Count(check => check.Message.Contains("emoji")));

        using var epub = ZipFile.OpenRead(Directory.GetFiles(_directory, "*.epub", SearchOption.AllDirectories).Single());
        Assert.Equal(!simpleEpub, epub.Entries.Any(entry => entry.Name.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains(epub.Entries, entry => entry.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && entry.Length > 0);
    }

    [Theory]
    [InlineData("<FictionBook>")]
    [InlineData("<!DOCTYPE FictionBook SYSTEM 'file:///never-read-me'><FictionBook />")]
    [InlineData("<FictionBook xmlns='wrong' />")]
    public void RejectsInvalidXmlAndDtdWithoutCopyingBookText(string xml)
    {
        var result = DiagnosticBookChecks.CheckFile(Write("invalid.fb2", xml));
        Assert.Contains(result, x => !x.Passed && !x.Warning);
        Assert.DoesNotContain(result, x => x.Message.Contains("never-read-me"));
    }

    [Fact]
    public void EmptyFb2DoesNotPassBecauseItsXmlIsValid()
    {
        var result = DiagnosticBookChecks.CheckFile(Write("empty.fb2", Fb2("")));
        Assert.Contains(result, x => !x.Passed && x.Message.Contains("глав 0"));
    }

    [Fact]
    public void FindsMissingFb2ImageAndDuplicateIds()
    {
        var result = DiagnosticBookChecks.CheckFile(Write("image.fb2", Fb2("<section id='same'><title><p>Глава</p></title><p id='same'>Текст</p><image xlink:href='#missing'/></section>")));
        Assert.Contains(result, x => !x.Passed && x.Message.Contains("binary-ссылок 1"));
        Assert.Contains(result, x => !x.Passed && x.Message.Contains("повторных id 1"));
    }

    [Fact]
    public void CountsOnlyMainFb2SectionsAndReportsMismatch()
    {
        var xml = Fb2("<section><title><p>Глава</p></title><p>Текст</p><section><p>Подраздел</p></section></section>")
            .Replace("</FictionBook>", "<body name='notes'><section><p>Примечание</p></section></body></FictionBook>");
        var path = Write("count.fb2", xml);
        Assert.DoesNotContain(DiagnosticBookChecks.CheckFile(path, 1), x => !x.Passed);
        Assert.Contains(DiagnosticBookChecks.CheckFile(path, 2), x => !x.Passed && x.Message.Contains("ожидается 2"));
    }

    [Fact]
    public void DuplicateAndNakedUrlAreWarningsWithoutPublishingText()
    {
        var result = DiagnosticBookChecks.CheckFile(Write("content.fb2", Fb2("<section><title><p>Секретное название</p></title><subtitle>Секретное название</subtitle><p>https://author.example/private-path</p></section>")), 1);
        Assert.Equal(2, result.Count(x => x.Warning));
        Assert.DoesNotContain(result, x => !x.Passed && !x.Warning);
        Assert.DoesNotContain(result, x => x.Message.Contains("Секретное") || x.Message.Contains("private-path"));
    }

    [Fact]
    public void EpubUsesSpineAndMetadataToExcludeCoverAndNavigation()
    {
        var path = Epub("<h1>Глава</h1><p id='text'>Текст</p><p><a href='#text'>Назад</a><a href='https://author.example/'>Автор</a></p>", extraPages: true);
        var result = DiagnosticBookChecks.CheckFile(path, 1);
        Assert.All(result, check => Assert.True(check.Passed, check.Message));
        Assert.Contains(result, x => x.Message == "EPUB: глав 1, ожидается 1");
    }

    [Theory]
    [InlineData("<img src='missing.png'/>", "внутренних файлов 1")]
    [InlineData("<a href='#missing'>Назад</a>", "якорей 1")]
    public void EpubDetectsDanglingImagesAndAnchors(string html, string expected)
    {
        var result = DiagnosticBookChecks.CheckFile(Epub("<h1>Глава</h1><p>Текст</p>" + html), 1);
        Assert.Contains(result, x => !x.Passed && x.Message.Contains(expected));
    }

    [Fact]
    public void EpubWithOnlyTitleIsNotContent()
    {
        var result = DiagnosticBookChecks.CheckFile(Epub("<h1>Глава</h1>"), 1);
        Assert.Contains(result, x => !x.Passed && x.Message.Contains("содержимое после заголовка"));
    }

    [Fact]
    public void EpubAcceptsBareTextAfterItsTitle()
    {
        Assert.DoesNotContain(DiagnosticBookChecks.CheckFile(Epub("<h1>Глава</h1>Текст без обёртки p"), 1), x => !x.Passed);
    }

    [Theory]
    [InlineData("<script>window.book = 'not chapter text';</script>")]
    [InlineData("<style>p { color: red; }</style>")]
    [InlineData("<template><p>Неактивный текст</p></template>")]
    [InlineData("<div><section><script>window.book = 'not chapter text';</script><style>p { color: red; }</style></section></div>")]
    [InlineData("<div><template><p>Неактивный текст</p><img src='image.png'/><svg xmlns='http://www.w3.org/2000/svg'/></template></div>")]
    public void EpubServiceSubtreesDoNotMakeAnEmptyChapterPass(string content)
    {
        var checks = DiagnosticBookChecks.CheckFile(Epub("<h1>Глава</h1>" + content, image: true), 1);
        var failure = Assert.Single(checks, x => !x.Passed);
        Assert.False(failure.Warning);
        Assert.Contains("содержимое после заголовка", failure.Message);
        Assert.DoesNotContain(checks, x => x.Message.Contains("window.book") || x.Message.Contains("Неактивный"));
    }

    [Theory]
    [InlineData("<script>window.book = 1;</script>")]
    [InlineData("<div><style>p { color: red; }</style><template><p>Неактивный текст</p></template></div>")]
    public void EpubServiceNodesBeforeTitleDoNotMakeTheTitleChapterContent(string prefix)
    {
        var checks = DiagnosticBookChecks.CheckFile(Epub(prefix + "<h1>Глава</h1>"), 1);
        Assert.Contains(checks, x => !x.Passed && !x.Warning && x.Message.Contains("содержимое после заголовка"));
    }

    [Theory]
    [InlineData("<div><script>window.book = 1;</script><p>Настоящий <em>текст</em>.</p><style>p { color: red; }</style></div>")]
    [InlineData("<div><template><p>Шаблон</p></template><img src='image.png'/></div>")]
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg'><rect width='10' height='10'/></svg>")]
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg'><image href='image.png'/></svg>")]
    public void EpubAcceptsActualTextAndImagesBesideServiceNodes(string content)
    {
        var checks = DiagnosticBookChecks.CheckFile(Epub("<script>window.book = 1;</script><h1>Глава</h1>" + content, image: true), 1);
        Assert.All(checks, check => Assert.True(check.Passed, check.Message));
    }

    [Fact]
    public void EpubStillChecksFootnoteTargetsAndDuplicateTitlesWithServiceNodes()
    {
        const string chapter = "<script>window.book = 1;</script><h1>Глава</h1><p>Глава</p>"
            + "<p id='reference'><a href='#note'>1</a></p><aside id='note'><p>Сноска <a href='#reference'>Назад</a></p></aside>";
        var checks = DiagnosticBookChecks.CheckFile(Epub(chapter), 1);
        Assert.DoesNotContain(checks, x => !x.Passed && !x.Warning);
        Assert.Contains(checks, x => x.Warning && x.Message.Contains("повтор названия"));
        var broken = DiagnosticBookChecks.CheckFile(Epub(chapter.Replace("href='#note'", "href='#missing'")), 1);
        Assert.Contains(broken, x => !x.Passed && !x.Warning && x.Message.Contains("якорей 1"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedTextWithDifferentTitlesIsWarning(bool epub)
    {
        var path = epub
            ? Epub("<h1>Глава 100</h1><p>Один и тот же текст.</p>", secondBody: "<h1>Глава 101</h1><p>Один  и тот же\nтекст.</p>")
            : Write("repeat.fb2", Fb2("<section><title><p>Глава 100</p></title><p>Один и тот же текст.</p></section><section><title><p>Глава 101</p></title><p>Один  и тот же\nтекст.</p></section>"));
        var result = DiagnosticBookChecks.CheckFile(path, 2);
        Assert.Single(result, x => x.Warning && x.Message.Contains("повтор текста"));
        Assert.DoesNotContain(result, x => !x.Passed && !x.Warning);
    }

    [Fact]
    public void ImageOnlyChaptersDoNotCountAsRepeatedText()
    {
        var xml = Fb2("<section><title><p>Первая</p></title><image xlink:href='#image'/></section><section><title><p>Вторая</p></title><image xlink:href='#image'/></section>")
            .Replace("</FictionBook>", "<binary id='image' content-type='image/png'>AA==</binary></FictionBook>");
        Assert.DoesNotContain(DiagnosticBookChecks.CheckFile(Write("images.fb2", xml), 2), x => x.Warning);
    }

    [Fact]
    public void EmptyEpubAndBrokenZipAreReportedAsFailures()
    {
        Assert.Contains(DiagnosticBookChecks.CheckFile(Epub("", emptySpine: true)), x => !x.Passed && x.Message.Contains("глав 0"));
        Assert.Contains(DiagnosticBookChecks.CheckFile(Write("broken.epub", "not a zip")), x => !x.Passed && !x.Warning);
    }

    [Fact]
    public async Task CancelledSelfTestDoesNotBuildFiles()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DiagnosticBookChecks.RunSelfTestAsync(_directory, cts.Token));
        Assert.Empty(Directory.GetFiles(_directory, "*.epub", SearchOption.AllDirectories));
    }

    private static string Fb2(string sections) => "<FictionBook xmlns='http://www.gribuser.ru/xml/fictionbook/2.0' xmlns:xlink='http://www.w3.org/1999/xlink'>"
        + "<description><title-info><book-title>Книга</book-title></title-info></description><body>" + sections + "</body></FictionBook>";

    private string Write(string name, string text)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    private string Epub(string body, bool extraPages = false, bool emptySpine = false, string secondBody = null, bool image = false)
    {
        var path = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".epub");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Add(zip, "mimetype", "application/epub+zip");
        Add(zip, "META-INF/container.xml", "<container xmlns='urn:oasis:names:tc:opendocument:xmlns:container'><rootfiles><rootfile full-path='EPUB/content.opf'/></rootfiles></container>");
        var extras = extraPages ? "<item id='cover' href='front.xhtml' media-type='application/xhtml+xml'/><item id='nav' href='navigation.xhtml' properties='nav' media-type='application/xhtml+xml'/>" : "";
        if (secondBody != null) extras += "<item id='chapter2' href='part2.xhtml' media-type='application/xhtml+xml'/>";
        if (image) extras += "<item id='image' href='image.png' media-type='image/png'/>";
        var refs = emptySpine ? "" : "<itemref idref='chapter'/>";
        if (secondBody != null) refs += "<itemref idref='chapter2'/>";
        if (extraPages) refs = "<itemref idref='cover'/><itemref idref='nav'/>" + refs;
        Add(zip, "EPUB/content.opf", "<package xmlns='http://www.idpf.org/2007/opf'><manifest><item id='chapter' href='part.xhtml' media-type='application/xhtml+xml'/>" + extras + "</manifest><spine>" + refs + "</spine>"
            + (extraPages ? "<guide><reference type='cover' href='front.xhtml'/></guide>" : "") + "</package>");
        Add(zip, "EPUB/part.xhtml", Xhtml(body));
        if (secondBody != null) Add(zip, "EPUB/part2.xhtml", Xhtml(secondBody));
        if (image)
        {
            using var stream = zip.CreateEntry("EPUB/image.png").Open();
            stream.Write(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
        }
        if (extraPages)
        {
            Add(zip, "EPUB/front.xhtml", Xhtml("<p>Обложка</p>"));
            Add(zip, "EPUB/navigation.xhtml", Xhtml("<nav><a href='part.xhtml'>Глава</a></nav>"));
        }
        return path;
    }

    private static string Xhtml(string body) => "<!DOCTYPE html SYSTEM 'https://example.invalid/not-loaded.dtd'><html xmlns='http://www.w3.org/1999/xhtml'><head><title>Книга</title></head><body>" + body + "</body></html>";
    private static void Add(ZipArchive zip, string name, string text)
    {
        using var stream = zip.CreateEntry(name).Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(text);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
