using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml.Linq;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Builders;
using Elib2Ebook.DomainServices.Configs;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elib2Ebook.DomainServices.Tests.Logic.Builders;

public sealed class GenreMetadataTests : IDisposable
{
    private static readonly XNamespace Fb2 = "http://www.gribuser.ru/xml/fictionbook/2.0";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "genre-metadata-" + Guid.NewGuid().ToString("N"));
    private Options Options => new() { SavePath = _directory, BookNamePattern = "{Book.Title}" };
    private static Book Book(params string[] genres) => new(new Uri("https://example.org/book"))
    {
        Title = "Synthetic", Author = new Author("Author"), Genres = genres,
        Chapters = [new Chapter { Title = "Chapter", Content = "<p>Read <em>the story</em> &amp; enjoy.</p>" }]
    };

    [Fact]
    public async Task Fb2WritesOnlyKnownCodesAndRetainsEveryOriginalNameInKeywords()
    {
        using var book = Book(" Фэнтези ", "фэнтези", "sf_fantasy", "Любовная фантастика", "Незнакомый жанр &amp; <literal>\u0001");
        await new Fb2Builder(Options, NullLogger.Instance).Build(book);
        var doc = XDocument.Load(Path.Combine(_directory, "Synthetic.fb2"));
        var metadata = doc.Root.Element(Fb2 + "description").Element(Fb2 + "title-info");
        Assert.Equal(["sf_fantasy", "love_sf"], metadata.Elements(Fb2 + "genre").Select(element => element.Value));
        Assert.Equal("Фэнтези, sf_fantasy, Любовная фантастика, Незнакомый жанр & <literal>", metadata.Element(Fb2 + "keywords").Value);
        Assert.Equal(["genre", "genre", "author", "book-title", "keywords", "lang"], metadata.Elements().Select(element => element.Name.LocalName));
        Assert.Empty(metadata.Descendants("literal"));
    }

    [Fact]
    public async Task UnknownGenreIsPreservedWithoutInventingFb2Classification()
    {
        using var book = Book("Авторское название жанра");
        await new Fb2Builder(Options, NullLogger.Instance).Build(book);
        var doc = XDocument.Load(Path.Combine(_directory, "Synthetic.fb2"));
        Assert.Equal("unrecognised", Assert.Single(doc.Descendants(Fb2 + "genre")).Value);
        Assert.Equal("Авторское название жанра", Assert.Single(doc.Descendants(Fb2 + "keywords")).Value);
    }

    [Fact]
    public async Task MissingGenresKeepPreviousMetadataBehavior()
    {
        using var book = Book();
        book.Genres = null;
        await new Fb2Builder(Options, NullLogger.Instance).Build(book);
        var doc = XDocument.Load(Path.Combine(_directory, "Synthetic.fb2"));
        Assert.Equal("unrecognised", Assert.Single(doc.Descendants(Fb2 + "genre")).Value);
        Assert.Empty(doc.Descendants(Fb2 + "keywords"));
        await new EpubBuilder(Options, NullLogger.Instance).Build(book);
        using var archive = ZipFile.OpenRead(Path.Combine(_directory, "Synthetic.epub"));
        Assert.Empty(ReadOpf(archive).Descendants(Dc + "subject"));
    }

    [Fact]
    public async Task EpubSubjectsPreserveNamesAndLeaveEveryOtherEntryByteIdentical()
    {
        using var book = Book();
        var builder = new EpubBuilder(Options, NullLogger.Instance);
        await builder.Build(book);
        var path = Path.Combine(_directory, "Synthetic.epub");
        Dictionary<string, string> before;
        using (var original = ZipFile.OpenRead(path)) before = HashEntries(original);
        book.Genres = ["Фэнтези", " ФЭНТЕЗИ ", "Незнакомый жанр &amp; <literal>"];
        // Проверяем преобразование одного готового EPUB: новая сборка EpubSharp
        // получает другой UID, который закономерно меняет NCX и другие файлы.
        var metadata = typeof(EpubBuilder).Assembly.GetType("Elib2Ebook.DomainServices.Misc.EpubGenreMetadata", throwOnError: true);
        await (Task)metadata.GetMethod("WriteAsync").Invoke(null, [path, book.Genres]);
        using var archive = ZipFile.OpenRead(path);
        Assert.Equal(["Фэнтези", "Незнакомый жанр & <literal>"], ReadOpf(archive).Descendants(Dc + "subject").Select(element => element.Value));
        var after = HashEntries(archive);
        Assert.Equal(before.Count, after.Count);
        foreach (var item in before) Assert.Equal(item.Value, after[item.Key]);
        Assert.Equal("mimetype", archive.Entries[0].FullName);
        Assert.Equal(archive.Entries[0].Length, archive.Entries[0].CompressedLength);
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    [Theory]
    [InlineData("fb2")]
    [InlineData("epub")]
    public async Task ReusedBuilderDoesNotLeakGenresToNextBook(string format)
    {
        BuilderBase builder = format == "fb2" ? new Fb2Builder(Options, NullLogger.Instance) : new EpubBuilder(Options, NullLogger.Instance);
        using var first = Book("Фэнтези");
        await builder.Build(first);
        if (format == "epub")
        {
            using var archive = ZipFile.OpenRead(Path.Combine(_directory, "Synthetic.epub"));
            Assert.Equal("Фэнтези", Assert.Single(ReadOpf(archive).Descendants(Dc + "subject")).Value);
        }
        using var next = Book();
        next.Title = "Second";
        await builder.Build(next);
        if (format == "fb2")
        {
            var doc = XDocument.Load(Path.Combine(_directory, "Second.fb2"));
            Assert.Equal("unrecognised", Assert.Single(doc.Descendants(Fb2 + "genre")).Value);
            Assert.Empty(doc.Descendants(Fb2 + "keywords"));
        }
        else
        {
            using var archive = ZipFile.OpenRead(Path.Combine(_directory, "Second.epub"));
            Assert.Empty(ReadOpf(archive).Descendants(Dc + "subject"));
        }
    }

    private static XDocument ReadOpf(ZipArchive archive)
    {
        using var stream = archive.Entries.Single(entry => entry.FullName.EndsWith(".opf")).Open();
        return XDocument.Load(stream);
    }
    private static Dictionary<string, string> HashEntries(ZipArchive archive)
        => archive.Entries.Where(entry => !entry.FullName.EndsWith(".opf")).ToDictionary(entry => entry.FullName, entry =>
        {
            using var stream = entry.Open();
            return Convert.ToHexString(SHA256.HashData(stream));
        });
    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }
}
