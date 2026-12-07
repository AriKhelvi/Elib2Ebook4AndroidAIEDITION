using System.IO.Compression;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Builders;
using Elib2Ebook.DomainServices.Configs;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elib2Ebook.DomainServices.Tests.Logic.Builders;

public sealed class CbzCompletenessTests
{
    [Theory]
    [InlineData("no-chapters")]
    [InlineData("null-images")]
    [InlineData("empty-images")]
    [InlineData("mixed")]
    public async Task MissingComicPagesFailBeforeExistingArchiveIsReplaced(string kind)
    {
        using var fixture = new Fixture();
        using var image = await fixture.Image("page.png", 1);
        var missing = new Chapter { Title = "Нет страниц", Content = "<p>Текстовая заглушка вместо страниц комикса</p>",
            Images = kind == "null-images" ? null : [] };
        using var book = fixture.Book(kind switch
        {
            "no-chapters" => [],
            "mixed" => [new Chapter { Title = "Скачанная глава", Images = [image] }, missing],
            _ => [missing]
        });
        byte[] previousArchive = [7, 6, 5, 4];
        await File.WriteAllBytesAsync(fixture.OutputFile, previousArchive);

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Builder.Build(book));

        Assert.Equal(previousArchive, await File.ReadAllBytesAsync(fixture.OutputFile));
    }

    [Fact]
    public async Task CompleteChaptersArePackedInChapterAndPageOrder()
    {
        using var fixture = new Fixture();
        using var first = await fixture.Image("first.png", 1);
        using var second = await fixture.Image("second.png", 2);
        using var third = await fixture.Image("third.png", 3);
        using var book = fixture.Book([new Chapter { Images = [first, second] }, new Chapter { Images = [third] }]);

        await fixture.Builder.Build(book);

        using var archive = ZipFile.OpenRead(fixture.OutputFile);
        Assert.Equal(3, archive.Entries.Count);
        for (var index = 0; index < archive.Entries.Count; index++)
        {
            using var stream = archive.Entries[index].Open();
            Assert.Equal(index + 1, stream.ReadByte());
            Assert.Equal(-1, stream.ReadByte());
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "e2e-cbz-completeness-" + Guid.NewGuid().ToString("N"));
        private string OutputDirectory => Path.Combine(_root, "out");
        public string OutputFile => Path.Combine(OutputDirectory, "Comic.cbz");
        public CbzBuilder Builder => new(new Options { SavePath = OutputDirectory, BookNamePattern = "{Book.Title}" }, NullLogger.Instance);

        public Fixture() => Directory.CreateDirectory(OutputDirectory);
        public Task<TempFile> Image(string name, byte content) => TempFile.Create(new Uri("https://example.test/" + name), _root, name, new byte[] { content });
        public Book Book(Chapter[] chapters) => new(new Uri("https://example.test/comic"))
            { Title = "Comic", Author = new Author("Author"), Chapters = chapters };
        public void Dispose()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }
}
