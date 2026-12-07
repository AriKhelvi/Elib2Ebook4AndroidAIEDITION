using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Builders;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.DomainServices.Misc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elib2Ebook.DomainServices.Tests.Logic.Builders;

public sealed class ChapterRangeFileNamesTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "range-file-names-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("fb2")]
    [InlineData("epub")]
    [InlineData("txt")]
    [InlineData("cbz")]
    public async Task DifferentSelectionsDoNotOverwriteEachOtherAndKeepOriginalPositions(string format)
    {
        var options = new Options { SavePath = _directory, BookNamePattern = "{Book.Title}" };
        using var getter = new RangeGetter(new BookGetterConfig(options, null, null, null, NullLogger.Instance));
        using var book = new Book(new Uri("https://example.test/book")) { Title = "Книга", Author = new Author("Автор") };
        using var page = format == "cbz"
            ? await TempFile.Create(new Uri("https://example.test/page.png"), Directory.CreateDirectory(Path.Combine(_directory, "tmp")).FullName, "page.png",
                Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j1ioAAAAASUVORK5CYII="))
            : null;
        var toc = Enumerable.Range(1, 200).Select(n => new Chapter
        {
            Title = "Том 1. Глава " + n, Content = "<p>Текст.</p>", Images = page == null ? [] : [page]
        }).ToArray();
        options.Start = 1;
        options.End = 100;
        book.Chapters = getter.Select(toc);
        await BuilderProvider.Get(format, options, NullLogger.Instance).Build(book);
        options.Start = 101;
        options.End = 200;
        book.Chapters = getter.Select(toc).Where((_, i) => i != 2).ToArray();
        await BuilderProvider.Get(format, options, NullLogger.Instance).Build(book);
        Assert.Equal(2, Directory.GetFiles(_directory).Length);
        Assert.True(File.Exists(Path.Combine(_directory, $"Книга [главы 1–100].{format}")));
        Assert.True(File.Exists(Path.Combine(_directory, $"Книга [главы 101–200].{format}")));
        Assert.Equal("Том 1. Глава 101", options.SelectedChapterRange.FirstTitle);
        Assert.Equal("Том 1. Глава 200", options.SelectedChapterRange.LastTitle);
        Assert.Equal("Книга", book.Title);
    }

    [Fact]
    public void NameBoundariesUsePositionsAndLongCustomPatternKeepsSuffix()
    {
        var options = new Options { StartName = "Том 2. Глава 1", EndName = "Том 2. Глава 2" };
        using var getter = new RangeGetter(new BookGetterConfig(options, null, null, null, NullLogger.Instance));
        getter.Select([new() { Title = "Том 1" }, new() { Title = options.StartName }, new() { Title = options.EndName }]);
        using var book = new Book(new Uri("https://example.test/book")) { Title = new string('Я', 99) + "🐠", Author = new Author("Автор") };
        var stem = BookNameBuilder.BuildFileStem("{Book.Title}", book, options.SelectedChapterRange);
        Assert.EndsWith(" [главы 2–3]", stem);
        Assert.True(stem.Length <= 100);
        Assert.DoesNotContain('\uD83D', stem);
    }

    [Fact]
    public void WholeBookClearsPreviousSelectionAndKeepsExistingName()
    {
        var options = new Options { End = 1 };
        using var getter = new RangeGetter(new BookGetterConfig(options, null, null, null, NullLogger.Instance));
        Chapter[] toc = [new() { Title = "Один" }, new() { Title = "Два" }];
        getter.Select(toc);
        Assert.Equal(" [глава 1]", options.SelectedChapterRange.FileSuffix);
        options.End = null;
        getter.Select(toc);
        Assert.Null(options.SelectedChapterRange);
        using var book = new Book(new Uri("https://example.test/book")) { Title = "Книга", Author = new Author("Автор") };
        Assert.Equal("Автор - Книга", BookNameBuilder.BuildFileStem("{Author.Name} - {Book.Title}", book, options.SelectedChapterRange));
    }

    private sealed class RangeGetter(BookGetterConfig config) : GetterBase(config)
    {
        protected override Uri SystemUrl => new("https://example.test");
        public override Task<Book> Get(Uri url) => throw new NotSupportedException();
        public Chapter[] Select(Chapter[] toc) => SliceToc(toc, c => c.Title).ToArray();
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
