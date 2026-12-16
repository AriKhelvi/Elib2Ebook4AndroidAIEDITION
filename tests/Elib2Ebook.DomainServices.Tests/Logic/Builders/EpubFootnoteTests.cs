using System.IO.Compression;
using System.Net;
using System.Text;
using System.Xml.Linq;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Builders;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.DomainServices.Misc.TempFolder;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elib2Ebook.DomainServices.Tests.Logic.Builders;

public sealed class EpubFootnoteTests
{
    private static readonly XNamespace Xhtml = "http://www.w3.org/1999/xhtml";
    private static readonly XNamespace Epub = "http://www.idpf.org/2007/ops";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task YandexNotesBecomeSemanticFootnotesWithReturnLinksAcrossChapters(bool simpleEpub)
    {
        // Разметка из пользовательского EPUB; текст полностью синтетический.
        using var config = Config();
        using var book = new Book(new Uri("https://example.test/book"))
        {
            Title = "Проверка сносок", Author = new Author("Автор"),
            Chapters = [
                new Chapter { Title = "Первая", Content = "<p>Текст <a class='footnote' id='ref1' href='#note1'>[1]</a> и <a class='footnote' id='ref2' href='#note1'>[1]</a>.</p><p><a href='#ordinary'>Обычная ссылка</a></p>" },
                new Chapter { Title = "Вторая", Content = "<p id='ordinary'>Обычный абзац.</p><div class='footnotes'><div class='footnote-content' id='note1'><div class='hsection1'><p>Текст <i>примечания</i>.</p><p>Второй абзац.</p></div></div></div>" }
            ]
        };
        var original = book.Chapters.Select(chapter => chapter.Content).ToArray();

        var docs = await Build(book, config.TempFolder.Path, simpleEpub);

        Assert.Equal(original, book.Chapters.Select(chapter => chapter.Content));
        var refs = docs.Values.SelectMany(doc => doc.Descendants(Xhtml + "a"))
            .Where(node => (string)node.Attribute(Epub + "type") == "noteref").ToArray();
        Assert.Equal(2, refs.Length);
        Assert.All(refs, node => Assert.Equal("doc-noteref", (string)node.Attribute("role")));
        var note = Assert.Single(docs.Values.SelectMany(doc => doc.Descendants(Xhtml + "aside")));
        Assert.Equal("footnote", (string)note.Attribute(Epub + "type"));
        Assert.Equal("doc-footnote", (string)note.Attribute("role"));
        Assert.Contains("Текст примечания.", note.Value);
        Assert.Contains("Второй абзац.", note.Value);
        Assert.Single(note.Descendants(Xhtml + "i"));
        Assert.Equal(2, note.Descendants(Xhtml + "a").Count(node => (string)node.Attribute("role") == "doc-backlink"));
        var ordinary = Assert.Single(docs.Values.SelectMany(doc => doc.Descendants(Xhtml + "a")), node => node.Value == "Обычная ссылка");
        Assert.Null(ordinary.Attribute(Epub + "type"));
        AssertLinksResolve(docs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportedFootnoteSemanticsAndBacklinksSurviveRebuilding(bool legacyClasses)
    {
        using var config = Config();
        using var getter = new ImportGetter(config);
        using var file = await TempFile.Create(null, config.TempFolder.Path, "source.epub", Source(legacyClasses));
        using var book = new Book(new Uri("https://example.test/book"))
        {
            Title = "Книга", Author = new Author("Автор"), Chapters = await getter.Import(file)
        };

        var docs = await Build(book, config.TempFolder.Path);

        var link = Assert.Single(docs.Values.SelectMany(doc => doc.Descendants(Xhtml + "a")), node => (string)node.Attribute(Epub + "type") == "noteref");
        Assert.Equal("[1]", link.Value);
        Assert.Contains(docs.Values.SelectMany(doc => doc.Descendants()), node => (string)node.Attribute(Epub + "type") == "footnote" && node.Value.Contains("Полный текст примечания"));
        Assert.Single(docs.Values.SelectMany(doc => doc.Descendants(Xhtml + "a")), node => (string)node.Attribute("role") == "doc-backlink");
        AssertLinksResolve(docs);
    }

    private static BookGetterConfig Config() => new(new Options(), new HttpClient(), new CookieContainer(), TempFolderFactory.Create(null), NullLogger.Instance);

    private static async Task<Dictionary<string, XDocument>> Build(Book book, string folder, bool simpleEpub = false)
    {
        var output = Path.Combine(folder, "out");
        await new EpubBuilder(new Options { SavePath = output, BookNamePattern = "notes", SimpleEpub = simpleEpub }, NullLogger.Instance).Build(book);
        using var zip = ZipFile.OpenRead(Path.Combine(output, "notes.epub"));
        return zip.Entries.Where(entry => entry.FullName.Contains("chapter-", StringComparison.Ordinal) && entry.FullName.EndsWith(".html", StringComparison.Ordinal))
            .ToDictionary(entry => entry.FullName, entry => { using var input = entry.Open(); return XDocument.Load(input); });
    }

    private static void AssertLinksResolve(Dictionary<string, XDocument> documents)
    {
        foreach (var (path, document) in documents)
        {
            Assert.Equal("http://www.idpf.org/2007/ops", document.Root!.GetNamespaceOfPrefix("epub")?.NamespaceName);
            foreach (var link in document.Descendants(Xhtml + "a"))
            {
                var uri = new Uri(new Uri("https://epub.test/" + path), (string)link.Attribute("href")!);
                var target = documents[Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'))];
                var id = Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));
                Assert.Single(target.Descendants(), node => (string)node.Attribute("id") == id);
            }
        }
    }

    private static byte[] Source(bool legacyClasses)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
        {
            void Add(string path, string value)
            {
                using var output = zip.CreateEntry(path).Open();
                output.Write(Encoding.UTF8.GetBytes(value));
            }
            Add("mimetype", "application/epub+zip");
            Add("META-INF/container.xml", "<container xmlns='urn:oasis:names:tc:opendocument:xmlns:container'><rootfiles><rootfile full-path='book.opf' media-type='application/oebps-package+xml'/></rootfiles></container>");
            Add("book.opf", "<package xmlns='http://www.idpf.org/2007/opf' version='2.0' unique-identifier='id'><metadata xmlns:dc='http://purl.org/dc/elements/1.1/'><dc:identifier id='id'>notes-test</dc:identifier><dc:title>Книга</dc:title><dc:language>ru</dc:language></metadata><manifest><item id='main' href='text.xhtml' media-type='application/xhtml+xml'/><item id='notes' href='notes.xhtml' media-type='application/xhtml+xml'/></manifest><spine><itemref idref='main'/><itemref idref='notes'/></spine></package>");
            var reference = legacyClasses ? "class='footnote'" : "epub:type='noteref' role='doc-noteref'";
            var note = legacyClasses ? "class='footnote-content'" : "epub:type='footnote' role='doc-footnote'";
            Add("text.xhtml", "<html xmlns='http://www.w3.org/1999/xhtml' xmlns:epub='http://www.idpf.org/2007/ops'><head><title>Глава</title></head><body><p>Основной текст<a id='ref' href='notes.xhtml#note' " + reference + ">[1]</a>.</p></body></html>");
            Add("notes.xhtml", "<html xmlns='http://www.w3.org/1999/xhtml' xmlns:epub='http://www.idpf.org/2007/ops'><head><title>Примечания</title></head><body><div id='note' " + note + "><p>Полный текст примечания</p></div></body></html>");
        }
        return memory.ToArray();
    }

    private sealed class ImportGetter(BookGetterConfig config) : GetterBase(config)
    {
        protected override Uri SystemUrl => new("https://example.test");
        public Task<IEnumerable<Chapter>> Import(TempFile file) => FillChaptersFromEpub(file);
        public override Task<Book> Get(Uri url) => throw new NotSupportedException();
    }
}
