using System.IO.Compression;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Builders;
using Elib2Ebook.DomainServices.Configs;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elib2Ebook.DomainServices.Tests.Logic.Builders;

public sealed class EpubBuilderReuseTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SecondBookDoesNotReuseChaptersOrMetadataEvenAfterFailure(bool firstFails)
    {
        var root = Path.Combine(Path.GetTempPath(), "epub-reuse-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = new Options { SavePath = root, BookNamePattern = "{Book.Title}" };
            var builder = new EpubBuilder(options, NullLogger.Instance);
            using var first = new Book(new Uri("https://example.org/one")) { Title = "First", Author = new Author("FirstAuthor"),
                Chapters = [new Chapter { Title = "OldChapter", Content = "<p>OldContent</p>" }] };
            if (firstFails)
            {
                Directory.CreateDirectory(Path.Combine(root, "First.epub"));
                var failure = await Record.ExceptionAsync(() => builder.Build(first));
                Assert.True(failure is IOException or UnauthorizedAccessException);
            }
            else await builder.Build(first);
            using var second = new Book(new Uri("https://example.org/two")) { Title = "Second", Author = new Author("SecondAuthor"),
                Chapters = [new Chapter { Title = "NewChapter", Content = "<p>NewContent</p>" }] };
            await builder.Build(second);
            using var archive = ZipFile.OpenRead(Path.Combine(root, "Second.epub"));
            var text = new List<string>();
            foreach (var entry in archive.Entries.Where(e => e.FullName.EndsWith(".html") || e.FullName.EndsWith(".opf")))
            {
                using var reader = new StreamReader(entry.Open());
                text.Add(await reader.ReadToEndAsync());
            }
            var all = string.Join("\n", text);
            Assert.Contains("NewContent", all);
            Assert.Contains("SecondAuthor", all);
            Assert.DoesNotContain("OldContent", all);
            Assert.DoesNotContain("FirstAuthor", all);
            Assert.DoesNotContain("OldChapter", all);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
