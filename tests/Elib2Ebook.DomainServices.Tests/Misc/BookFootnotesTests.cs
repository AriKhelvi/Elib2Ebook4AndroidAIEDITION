using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Misc;
using HtmlAgilityPack;

namespace Elib2Ebook.DomainServices.Tests.Misc;

public sealed class BookFootnotesTests
{
    [Theory]
    [InlineData("class='footnote'")]
    [InlineData("epub:type='noteref'")]
    [InlineData("role='doc-noteref'")]
    [InlineData("rel='note'")]
    public void ExplicitReferencesNormalizeTheirExistingBlockTargets(string marker)
    {
        var prepared = BookFootnotes.Prepare([Chapter($"<p><a {marker} href='#n'>§</a></p><p id='n'>Примечание</p>")]);
        var doc = Parse(prepared[0].Content);
        var reference = Assert.Single(doc.DocumentNode.Descendants("a"), BookFootnotes.IsReference);
        var note = Assert.Single(doc.DocumentNode.Descendants(), BookFootnotes.IsNote);

        Assert.Equal("n", note.GetAttributeValue("id", ""));
        Assert.Equal("#n", reference.GetAttributeValue("href", ""));
        Assert.Equal("noteref", reference.GetAttributeValue("epub:type", ""));
        Assert.Equal("doc-noteref", reference.GetAttributeValue("role", ""));
        Assert.Equal("doc-footnote", note.GetAttributeValue("role", ""));
        Assert.Equal("p", note.Name);
        Assert.Empty(note.Descendants("p")); // Обратная ссылка не создаёт вложенный абзац.
        var backlink = Assert.Single(note.Descendants("a"));
        Assert.Equal("#" + reference.GetAttributeValue("id", ""), backlink.GetAttributeValue("href", ""));
        Assert.False(BookFootnotes.IsReference(backlink));
    }

    [Theory]
    [InlineData("class='footnote-content'", "footnote")]
    [InlineData("epub:type='footnote'", "footnote")]
    [InlineData("epub:type='endnote'", "endnote")]
    [InlineData("role='doc-footnote'", "footnote")]
    [InlineData("role='doc-endnote'", "endnote")]
    public void KnownNoteTargetMakesPlainAnchorAReference(string marker, string type)
    {
        var prepared = BookFootnotes.Prepare([Chapter($"<p><a href='#n'>Примечание</a></p><div id='n' {marker}><p>Текст</p></div>")]);
        var doc = Parse(prepared[0].Content);
        var note = doc.GetElementbyId("n");

        Assert.Equal(type, note.GetAttributeValue("epub:type", ""));
        Assert.Single(doc.DocumentNode.Descendants("a"), BookFootnotes.IsReference);
        Assert.Single(note.Descendants("a"));
    }

    [Fact]
    public void TargetDescendantResolvesToExplicitNoteContainerWithoutLosingItsAnchor()
    {
        var prepared = BookFootnotes.Prepare([Chapter("<p><a href='#inside'>[1]</a></p><aside id='n' epub:type='footnote'><p><span id='inside'></span>Текст</p></aside>")]);
        var doc = Parse(prepared[0].Content);

        Assert.Equal("#n", Assert.Single(doc.DocumentNode.Descendants("a"), BookFootnotes.IsReference).GetAttributeValue("href", ""));
        Assert.NotNull(doc.GetElementbyId("inside"));
        Assert.Equal("aside", doc.GetElementbyId("n").Name);
    }

    [Fact]
    public void DuplicateIdsAcrossChaptersUseLocalTargetsAndPreserveAliases()
    {
        const string content = "<p><a id='r' class='footnote' href='#n'>[1]</a><a href='#ordinary'>Переход</a></p><div class='footnote-content' id='n'><p>Примечание</p></div><p id='ordinary'>Раздел</p>";
        var prepared = BookFootnotes.Prepare([Chapter(content), Chapter(content)]);
        var noteIds = new List<string>();
        var referenceIds = new List<string>();
        foreach (var chapter in prepared)
        {
            var doc = Parse(chapter.Content);
            var note = Assert.Single(doc.DocumentNode.Descendants(), BookFootnotes.IsNote);
            var reference = Assert.Single(doc.DocumentNode.Descendants("a"), BookFootnotes.IsReference);
            noteIds.Add(note.GetAttributeValue("id", ""));
            referenceIds.Add(reference.GetAttributeValue("id", ""));
            Assert.Equal("#" + noteIds[^1], reference.GetAttributeValue("href", ""));
            Assert.Equal("#" + referenceIds[^1], Assert.Single(note.Descendants("a")).GetAttributeValue("href", ""));
            Assert.Contains(note.Descendants("span"), node => node.GetAttributeValue("id", "") == "n");
            Assert.Contains(doc.DocumentNode.Descendants("span"), node => node.GetAttributeValue("id", "") == "r");
            Assert.Contains(doc.DocumentNode.Descendants("a"), node => node.GetAttributeValue("href", "") == "#ordinary" && !BookFootnotes.IsReference(node));
        }
        Assert.Equal(2, noteIds.Distinct().Count());
        Assert.Equal(2, referenceIds.Distinct().Count());
        Assert.Equal(4, noteIds.Concat(referenceIds).Distinct().Count());
    }

    [Fact]
    public void UniqueCrossChapterTargetGetsBacklinksToEveryReference()
    {
        var prepared = BookFootnotes.Prepare([
            Chapter("<p><a id='r1' class='footnote' href='#n'>[1]</a> <a id='r2' href='#n'>Ещё раз</a></p>"),
            Chapter("<section class='footnote-content' id='n'><p>Примечание</p></section>")
        ]);
        var refs = Parse(prepared[0].Content).DocumentNode.Descendants("a").ToArray();
        var note = Parse(prepared[1].Content).GetElementbyId("n");

        Assert.All(refs, reference => Assert.True(BookFootnotes.IsReference(reference)));
        Assert.Equal(new[] { "#r1", "#r2" }, note.Descendants("a").Select(node => node.GetAttributeValue("href", "")));
        Assert.Equal("n", note.GetAttributeValue("id", ""));
    }

    [Fact]
    public void OrdinaryBrokenExternalAndAmbiguousLinksAreNotGuessed()
    {
        const string source = "<p><a href='#ordinary'>1</a><a class='footnote' href='#missing'>2</a><a class='footnote' href='https://example.test/#n'>3</a><a class='footnote' href='chapter.html#n'>4</a><a class='footnote' href='#n'>5</a></p><p id='ordinary'>Раздел</p>";
        const string target = "<div class='footnote-content' id='n'><p>Текст</p></div>";

        var prepared = BookFootnotes.Prepare([Chapter(source), Chapter(target), Chapter(target)]);

        Assert.Equal(source, prepared[0].Content);
        Assert.Equal(target, prepared[1].Content);
        Assert.Equal(target, prepared[2].Content);
    }

    [Fact]
    public void AmbiguousSameChapterAnchorIsNotResolvedEvenForExplicitReference()
    {
        const string source = "<p><a class='footnote' href='#n'>1</a></p><div class='footnote-content' id='n'>Первое</div><div class='footnote-content' id='n'>Второе</div>";

        Assert.Equal(source, BookFootnotes.Prepare([Chapter(source)])[0].Content);
    }

    [Fact]
    public void PreparationClonesChaptersPreservesImagesAndLiteralMarkupAndIsIdempotent()
    {
        var images = new List<TempFile>();
        var original = Chapter("<p>&lt;script&gt; — буквальный текст <a id='r' class='footnote' href='#n'>[1]</a></p><div id='n' class='footnote-content'><p>Примечание <a class='footnote' role='doc-backlink' href='#r'>Назад</a></p></div>");
        original.Images = images;
        var content = original.Content;

        var once = BookFootnotes.Prepare([original]);
        var twice = BookFootnotes.Prepare(once);

        Assert.NotSame(original, once[0]);
        Assert.Equal(content, original.Content);
        Assert.Same(images, once[0].Images);
        Assert.Same(images, twice[0].Images);
        Assert.Equal(original.Title, once[0].Title);
        Assert.Equal(once[0].Content, twice[0].Content);
        Assert.Contains("&lt;script&gt;", twice[0].Content);
        var doc = Parse(twice[0].Content);
        Assert.Empty(doc.DocumentNode.Descendants("script"));
        Assert.Single(doc.DocumentNode.Descendants("a"), BookFootnotes.IsReference);
        Assert.Single(doc.GetElementbyId("n").Descendants("a"));
    }

    [Fact]
    public void GeneratedIdsDoNotCollideWithExistingUnrelatedAnchors()
    {
        var source = Chapter("<p><a class='footnote' href='#n'>1</a></p><div class='footnote-content' id='n'>Примечание</div>");
        var first = BookFootnotes.Prepare([source]);
        var generated = Assert.Single(Parse(first[0].Content).DocumentNode.Descendants("a"), BookFootnotes.IsReference).GetAttributeValue("id", "");
        var occupied = Chapter("<p id='" + generated + "'>Другой раздел</p>");

        var prepared = BookFootnotes.Prepare([source, occupied]);

        var reference = Assert.Single(Parse(prepared[0].Content).DocumentNode.Descendants("a"), BookFootnotes.IsReference);
        Assert.NotEqual(generated, reference.GetAttributeValue("id", ""));
        Assert.Equal(occupied.Content, prepared[1].Content);
    }

    [Fact]
    public void PlainLinkBeforeExplicitReferenceToSameNewNoteIsHandledInOnePreparation()
    {
        var original = Chapter("<p><a id='plain' href='#n'>См. примечание</a> <a id='explicit' class='footnote' href='#n'>[1]</a></p><p id='n'>Примечание</p>");

        var first = BookFootnotes.Prepare([original]);
        var second = BookFootnotes.Prepare(first);

        Assert.Equal(first[0].Content, second[0].Content);
        var doc = Parse(first[0].Content);
        Assert.Equal(2, doc.DocumentNode.Descendants("a").Count(BookFootnotes.IsReference));
        Assert.Equal(new[] { "#plain", "#explicit" }, doc.GetElementbyId("n").Descendants("a").Select(link => link.GetAttributeValue("href", "")));
    }

    [Fact]
    public void LinkToDescendantOfNewlyConfirmedNoteIsAlsoIdempotent()
    {
        var original = Chapter("<p><a id='plain' href='#inside'>Примечание</a> <a id='explicit' class='footnote' href='#n'>[1]</a></p><div id='n'><p><span id='inside'></span>Текст</p></div>");

        var first = BookFootnotes.Prepare([original]);
        var second = BookFootnotes.Prepare(first);

        Assert.Equal(first[0].Content, second[0].Content);
        var doc = Parse(first[0].Content);
        Assert.Equal(2, doc.DocumentNode.Descendants("a").Count(BookFootnotes.IsReference));
        Assert.NotNull(doc.GetElementbyId("inside"));
    }

    [Fact]
    public void BareAnchorDoesNotPromoteItsWholeChapterContainerToNote()
    {
        const string content = "<p><a class='footnote' href='#n'>1</a></p><div id='chapter'><a id='n'></a><h2>Глава</h2><p>Весь основной текст</p></div>";

        var result = BookFootnotes.Prepare([Chapter(content)]);

        Assert.Equal(content, result[0].Content);
        Assert.False(BookFootnotes.IsNote(Parse(result[0].Content).GetElementbyId("chapter")));
    }

    [Fact]
    public void ListNoteKeepsListItemRoleWhileReceivingEpubSemantics()
    {
        var result = BookFootnotes.Prepare([Chapter("<p><a class='footnote' href='#n'>1</a></p><ol><li id='n' role='doc-footnote'>Примечание</li></ol>")]);
        var note = Parse(result[0].Content).GetElementbyId("n");

        Assert.Equal("li", note.Name);
        Assert.Equal("footnote", note.GetAttributeValue("epub:type", ""));
        Assert.False(note.Attributes.Contains("role"));
        Assert.Single(note.Descendants("a"));
    }

    private static Chapter Chapter(string content) => new() { Title = "Глава", Content = content };
    private static HtmlDocument Parse(string html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);
        return document;
    }
}
