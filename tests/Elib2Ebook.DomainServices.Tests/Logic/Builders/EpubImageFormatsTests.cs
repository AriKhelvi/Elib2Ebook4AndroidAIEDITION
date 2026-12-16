using System.IO.Compression;
using System.Xml.Linq;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Builders;
using Elib2Ebook.DomainServices.Configs;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elib2Ebook.DomainServices.Tests.Logic.Builders;

public sealed class EpubImageFormatsTests
{
    [Theory]
    [InlineData("webp", "image/webp")]
    [InlineData("avif", "image/avif")]
    [InlineData("jxl", "image/jxl")]
    [InlineData("png", "image/png")]
    [InlineData("png", "image/png", true)]
    [InlineData("jpg", "image/jpeg")]
    public async Task CoverAndChapterImageKeepTheirSourceFormatAndBytes(string extension, string mime, bool simpleEpub = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "e2e-epub-image-format-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // Проверяется упаковка, а не декодер изображения: байты непрозрачны для EpubWriter.
            byte[] coverBytes = [1, 3, 3, 7];
            byte[] imageBytes = [2, 4, 6, 8];
            using var book = new Book(new Uri("https://example.test/book")) { Title = "Test", Author = new Author("Author") };
            book.Cover = await TempFile.Create(new Uri("https://example.test/cover." + extension), root, "cover." + extension, coverBytes);
            using var illustration = await TempFile.Create(new Uri("https://example.test/image." + extension), root, "image." + extension, imageBytes);
            book.Chapters = [new Chapter { Title = "Chapter", Content = "<p>Text</p><img style='width:1em' src='" + illustration.FullName + "'>", Images = [illustration] }];
            var output = Path.Combine(root, "out");

            await new EpubBuilder(new Options { SavePath = output, BookNamePattern = "{Book.Title}", SimpleEpub = simpleEpub }, NullLogger.Instance).Build(book);

            using var zip = ZipFile.OpenRead(Path.Combine(output, "Test.epub"));
            var packageEntry = Assert.Single(zip.Entries, entry => entry.FullName.EndsWith(".opf"));
            using var packageStream = packageEntry.Open();
            var package = XDocument.Load(packageStream);
            var items = package.Descendants().Where(node => node.Name.LocalName == "item").ToArray();
            var cover = Assert.Single(items, item => ((string)item.Attribute("properties") ?? "")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("cover-image"));
            var image = Assert.Single(items, item => (string)item.Attribute("href") == illustration.FullName);
            Assert.Equal(mime, (string)cover.Attribute("media-type"));
            Assert.Equal(mime, (string)image.Attribute("media-type"));
            Assert.EndsWith(extension == "jpg" ? ".jpeg" : "." + extension, (string)cover.Attribute("href"));
            Assert.Equal(coverBytes, await Read(zip, (string)cover.Attribute("href")));
            Assert.Equal(imageBytes, await Read(zip, illustration.FullName));
            var chapter = XDocument.Parse(System.Text.Encoding.UTF8.GetString(await Read(zip, "chapter-1.html")));
            Assert.Equal("width:1em", (string)Assert.Single(chapter.Descendants(), node => node.Name.LocalName == "img").Attribute("style"));
            Assert.True(File.Exists(illustration.FilePath));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<byte[]> Read(ZipArchive zip, string name)
    {
        using var stream = Assert.Single(zip.Entries, entry => entry.FullName.EndsWith("/" + name, StringComparison.Ordinal)).Open();
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);
        return bytes.ToArray();
    }
}
