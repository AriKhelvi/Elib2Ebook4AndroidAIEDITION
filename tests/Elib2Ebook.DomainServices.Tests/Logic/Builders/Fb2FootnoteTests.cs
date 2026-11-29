using System.Xml;
using System.Xml.Linq;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Builders;
using Elib2Ebook.DomainServices.Configs;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elib2Ebook.DomainServices.Tests.Logic.Builders;

public sealed class Fb2FootnoteTests : IDisposable
{
    private static readonly XNamespace Ns = "http://www.gribuser.ru/xml/fictionbook/2.0";
    private static readonly XNamespace Xlink = "http://www.w3.org/1999/xlink";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "fb2-notes-" + Guid.NewGuid());
    public Fb2FootnoteTests() => Directory.CreateDirectory(_directory);

    [Theory]
    [InlineData("epub:type='noteref'", "epub:type='footnote'")]
    [InlineData("role='doc-noteref'", "role='doc-endnote'")]
    [InlineData("rel='note'", "class='footnote-content'")]
    [InlineData("class='small footnote'", "epub:type='endnote'")]
    public async Task SemanticNotesMoveToNotesBodyWithValidReferenceAndBacklink(string reference, string definition)
    {
        var html = $"<p>Основной текст<a {reference} href='#note' id='ref'>1</a>.</p>" +
            $"<aside {definition} id='note'><p>Полный текст примечания: <strong>важно</strong>, &amp; &lt;пример&gt; 😀.</p><p>Продолжение.</p></aside>";
        using var book = BookWith(html);
        var doc = await Build(book);
        var main = MainBody(doc);
        var notes = Notes(doc);
        var note = Assert.Single(notes.Elements(Ns + "section"));
        var link = Assert.Single(main.Descendants(Ns + "a"));
        Assert.Equal("note", link.Attribute("type")?.Value);
        Assert.Equal("#" + note.Attribute("id")!.Value, link.Attribute(Xlink + "href")!.Value);
        Assert.DoesNotContain("Полный текст примечания", main.Value);
        Assert.Contains("Полный текст примечания: важно, & <пример> 😀.", note.Value);
        Assert.Contains("Продолжение.", note.Value);
        Assert.Equal("важно", Assert.Single(note.Descendants(Ns + "strong")).Value);
        var backward = Assert.Single(note.Descendants(Ns + "a"));
        Assert.Null(backward.Attribute("type"));
        Assert.Contains(main.Descendants(), element => "#" + (string)element.Attribute("id") == (string)backward.Attribute(Xlink + "href"));
        Assert.Equal(html, Assert.Single(book.Chapters).Content);
        AssertValidLocalLinks(doc);
    }

    [Fact]
    public async Task TwoReferencesShareOneCompleteNoteAndBothCanReturnToText()
    {
        using var book = BookWith("<p>Первое<a role='doc-noteref' href='#n' id='r1'>1</a></p>" +
            "<p>Второе<a role='doc-noteref' href='#n' id='r2'>1</a></p>" +
            "<div role='doc-footnote' id='n'><p>Единственное примечание.</p></div>");
        var doc = await Build(book);
        var note = Assert.Single(Notes(doc).Elements(Ns + "section"));
        var refs = MainBody(doc).Descendants(Ns + "a").ToArray();
        Assert.Equal(2, refs.Length);
        Assert.All(refs, link => Assert.Equal("#" + (string)note.Attribute("id"), (string)link.Attribute(Xlink + "href")));
        var back = note.Descendants(Ns + "a").ToArray();
        Assert.Equal(2, back.Length);
        Assert.Equal(2, back.Select(link => (string)link.Attribute(Xlink + "href")).Distinct().Count());
        AssertValidLocalLinks(doc);
    }

    [Fact]
    public async Task RepeatedChapterIdsStayLocalAndUniqueCrossChapterNoteResolves()
    {
        using var book = BookWith("<p>Первый<a class='footnote' href='#n'>1</a> <a rel='note' href='#unique'>2</a></p>" +
            "<p class='footnote-content' id='n'>Примечание первой главы.</p>");
        book.Chapters = book.Chapters.Append(new Chapter
        {
            Title = "Вторая",
            Content = "<p>Второй<a class='footnote' href='#n'>1</a></p><p class='footnote-content' id='n'>Примечание второй главы.</p>" +
                "<aside role='doc-footnote' id='unique'><p>Общая межглавная сноска.</p></aside>"
        }).ToArray();
        var doc = await Build(book);
        var notes = Notes(doc).Elements(Ns + "section").ToArray();
        Assert.Equal(3, notes.Length);
        var main = MainBody(doc).Elements(Ns + "section").ToArray();
        var first = main[0].Descendants(Ns + "a").ToArray();
        var second = Assert.Single(main[1].Descendants(Ns + "a"));
        Assert.Equal(Target(notes, "Примечание первой главы."), (string)first[0].Attribute(Xlink + "href"));
        Assert.Equal(Target(notes, "Общая межглавная сноска."), (string)first[1].Attribute(Xlink + "href"));
        Assert.Equal(Target(notes, "Примечание второй главы."), (string)second.Attribute(Xlink + "href"));
        Assert.All(main.SelectMany(section => section.Descendants(Ns + "a")), link => Assert.Equal("note", (string)link.Attribute("type")));
        AssertValidLocalLinks(doc);
    }

    [Fact]
    public async Task NumericOrdinaryLinksAndUnresolvedSemanticReferencesDoNotBecomeNotes()
    {
        using var book = BookWith("<p><a href='#ordinary'>1</a> <a rel='note' href='#missing'>2</a> " +
            "<a role='doc-noteref' href='https://foreign.example/#n'>3</a></p>" +
            "<p id='ordinary'>Обычная цель.</p><p class='footnote-content' id='n'>Примечание без локальной ссылки.</p>");
        var doc = await Build(book);
        Assert.Single(doc.Root!.Elements(Ns + "body"));
        Assert.Contains("Примечание без локальной ссылки.", MainBody(doc).Value);
        Assert.All(doc.Descendants(Ns + "a"), link => Assert.Null(link.Attribute("type")));
        Assert.Equal("#missing", doc.Descendants(Ns + "a").Single(link => link.Value == "2").Attribute(Xlink + "href")!.Value);
        Assert.Equal("https://foreign.example/#n", doc.Descendants(Ns + "a").Single(link => link.Value == "3").Attribute(Xlink + "href")!.Value);
    }

    [Fact]
    public async Task AmbiguousSameChapterIdDoesNotChooseAnArbitraryPopup()
    {
        using var book = BookWith("<p>Текст<a rel='note' href='#n'>1</a></p>" +
            "<aside role='doc-footnote' id='n'><p>Первое значение.</p></aside>" +
            "<aside role='doc-footnote' id='n'><p>Второе значение.</p></aside>");
        var doc = await Build(book);
        Assert.Single(doc.Root!.Elements(Ns + "body"));
        Assert.Contains("Первое значение.", MainBody(doc).Value);
        Assert.Contains("Второе значение.", MainBody(doc).Value);
        Assert.Null(Assert.Single(doc.Descendants(Ns + "a")).Attribute("type"));
        AssertValidLocalLinks(doc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelfReferenceDoesNotBecomePopupEvenIfAnotherLinkExtractsItsParent(bool externalReference)
    {
        using var book = BookWith((externalReference ? "<p>Основной текст<a rel='note' href='#n'>1</a>.</p>" : "") +
            "<aside role='doc-footnote' id='n'><p>Текст<a rel='note' href='#n'>Ссылка на себя</a>.</p></aside>");
        var doc = await Build(book);
        Assert.Equal(externalReference ? 2 : 1, doc.Root!.Elements(Ns + "body").Count());
        Assert.Contains("Текст", externalReference ? Notes(doc).Value : MainBody(doc).Value);
        Assert.Null(doc.Descendants(Ns + "a").Single(link => link.Value == "Ссылка на себя").Attribute("type"));
        AssertValidLocalLinks(doc);
    }

    [Fact]
    public async Task NestedNotesAreSeparatedWithoutLosingOrDuplicatingEitherText()
    {
        using var book = BookWith("<p>Основной текст<a rel='note' href='#outer'>1</a>.</p>" +
            "<aside role='doc-footnote' id='outer'><p>Внешнее примечание<a rel='note' href='#inner'>2</a>.</p>" +
            "<aside role='doc-footnote' id='inner'><p>Вложенное примечание.</p></aside><p>Конец внешнего.</p></aside>");
        var doc = await Build(book);
        var notes = Notes(doc).Elements(Ns + "section").ToArray();
        Assert.Equal(2, notes.Length);
        var outer = Assert.Single(notes, note => note.Value.Contains("Внешнее примечание", StringComparison.Ordinal));
        var inner = Assert.Single(notes, note => note.Value.Contains("Вложенное примечание", StringComparison.Ordinal));
        Assert.Contains("Конец внешнего.", outer.Value);
        Assert.DoesNotContain("Вложенное примечание", outer.Value);
        Assert.DoesNotContain("Внешнее примечание", inner.Value);
        Assert.DoesNotContain("примечание", MainBody(doc).Value);
        AssertValidLocalLinks(doc);
    }

    [Fact]
    public async Task NotesOnlyChapterMovesWithoutDuplicatingItsTextAndKeepsImageBinary()
    {
        using var image = await TempFile.Create(new Uri("https://example.com/note.png"), _directory, "note.png", new byte[] { 137, 80, 78, 71 });
        using var book = BookWith("<p>Текст<a epub:type='noteref' href='#note'>1</a>.</p>");
        book.Chapters = book.Chapters.Append(new Chapter
        {
            Title = "Примечания",
            Content = "<div epub:type='footnote' id='note'><p>Текст с картинкой<img src='note.png'></p><p>Последняя строка.</p></div>",
            Images = [image]
        }).ToArray();
        var doc = await Build(book);
        Assert.Single(MainBody(doc).Elements(Ns + "section"));
        Assert.DoesNotContain("Последняя строка.", MainBody(doc).Value);
        Assert.Contains("Последняя строка.", Notes(doc).Value);
        var binary = Assert.Single(doc.Root!.Elements(Ns + "binary"));
        var img = Assert.Single(Notes(doc).Descendants(Ns + "image"));
        Assert.Equal("#" + (string)binary.Attribute("id"), (string)img.Attribute(Xlink + "href"));
        Assert.Equal(image.Content, Convert.FromBase64String(binary.Value));
        AssertValidLocalLinks(doc);
    }

    [Fact]
    public async Task ReusingBuilderDoesNotKeepPreviousNotesOrNoteLinkType()
    {
        var builder = CreateBuilder();
        using var first = BookWith("<p>Текст<a rel='note' href='#n'>1</a></p><p class='footnote-content' id='n'>Старое примечание.</p>");
        await Build(first, builder);
        using var second = BookWith("<p id='n'>Обычный текст <a href='#n'>ссылка</a>.</p>");
        var doc = await Build(second, builder);
        Assert.Single(doc.Root!.Elements(Ns + "body"));
        Assert.DoesNotContain("Старое примечание", doc.Root.Value);
        Assert.Null(Assert.Single(doc.Descendants(Ns + "a")).Attribute("type"));
        AssertValidLocalLinks(doc);
    }

    private static string Target(IEnumerable<XElement> notes, string text) => "#" + (string)notes.Single(note => note.Value.Contains(text, StringComparison.Ordinal)).Attribute("id");
    private static XElement MainBody(XDocument doc) => doc.Root!.Elements(Ns + "body").Single(body => body.Attribute("name") == null);
    private static XElement Notes(XDocument doc) => doc.Root!.Elements(Ns + "body").Single(body => (string)body.Attribute("name") == "notes");
    private static void AssertValidLocalLinks(XDocument doc)
    {
        var ids = doc.Descendants().Attributes("id").Select(attribute => attribute.Value).ToArray();
        Assert.Equal(ids.Length, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.All(ids, id => Assert.Equal(id, XmlConvert.VerifyNCName(id)));
        foreach (var link in doc.Descendants().Attributes(Xlink + "href").Where(attribute => attribute.Value.StartsWith('#')))
            Assert.Contains(link.Value[1..], ids);
    }
    private static Book BookWith(string html) => new(new Uri("https://example.com/book"))
    { Title = "Книга", Author = new Author("Автор"), Chapters = [new() { Title = "Глава", Content = html }] };
    private Fb2Builder CreateBuilder() => new(new Options(["https://example.com/book"])
    { Format = ["fb2"], SavePath = _directory, BookNamePattern = "{Book.Title}" }, NullLogger.Instance);
    private async Task<XDocument> Build(Book book, Fb2Builder builder = null)
    {
        await (builder ?? CreateBuilder()).Build(book);
        return XDocument.Load(Path.Combine(_directory, "Книга.fb2"));
    }
    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }
}
