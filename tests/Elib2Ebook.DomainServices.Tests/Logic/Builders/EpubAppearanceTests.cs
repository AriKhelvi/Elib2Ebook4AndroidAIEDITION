using System.IO.Compression;
using System.Xml.Linq;
using E2E.Droid.Services;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Builders;
using Elib2Ebook.DomainServices.Configs;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elib2Ebook.DomainServices.Tests.Logic.Builders;

public sealed class EpubAppearanceTests
{
    [Fact]
    public async Task BothModesKeepChapterLinksAndEmphasisWithoutChangingTheSource()
    {
        var directory = Directory.CreateTempSubdirectory("e2e-epub-styles-");
        try
        {
            const string markup = """
                <style id="start">.quote { color: gray; }</style>
                <link rel="stylesheet" href="https://example.test/source.css" />
                <p class="quote" style="font: 14px Arial; color: red; text-align: right; background-color: white">
                <font face="Arial" color="#777" size="3"><em>Письмо</em></font>
                <a href="#target" style="font-size:10px">Далее</a></p>
                <p bgcolor="#bbb"><strong>Текст</strong> &lt;style&gt;</p>
                <svg xmlns="http://www.w3.org/2000/svg"><circle r="5" style="fill:blue"/></svg>
                """;
            using var book = new Book(new Uri("https://example.test/book"))
            {
                Title = "Оформление", Author = new Author("Автор"),
                Chapters = [
                    new Chapter { Title = "Первая", Content = markup },
                    new Chapter { Title = "Вторая", Content = "<p id='target'>Продолжение <a href='#start'>К началу</a></p>" }
                ]
            };
            var options = new Options { SavePath = directory.FullName, BookNamePattern = "book" };
            Assert.False(options.SimpleEpub);
            var builder = new EpubBuilder(options, NullLogger.Instance);
            foreach (var simple in new[] { true, false })
            {
                options.SimpleEpub = simple;
                await builder.Build(book);
                Assert.Equal(markup, book.Chapters.First().Content);
                var path = Path.Combine(directory.FullName, "book.epub");
                Assert.All(DiagnosticBookChecks.CheckFile(path, 2), check => Assert.True(check.Passed, check.Message));
                using var archive = ZipFile.OpenRead(path);
                using var cssReader = new StreamReader(Assert.Single(archive.Entries, e => e.Name == "stylesheet.css").Open());
                var css = await cssReader.ReadToEndAsync();
                using var stream = Assert.Single(archive.Entries, e => e.Name == "chapter-1.html").Open();
                var document = XDocument.Load(stream);
                XNamespace html = "http://www.w3.org/1999/xhtml";
                Assert.Equal("stylesheet.css", (string)document.Descendants(html + "head").Single().Element(html + "link")!.Attribute("href"));
                Assert.Equal("Письмо", Assert.Single(document.Descendants(html + "em")).Value);
                Assert.Equal("Текст", Assert.Single(document.Descendants(html + "strong")).Value);
                Assert.Equal("chapter-2.html#target", Assert.Single(document.Descendants(html + "a").Attributes("href")).Value);
                Assert.Single(document.Descendants(), element => (string)element.Attribute("id") == "start");
                Assert.Contains("<style>", document.Root!.Value);
                var body = document.Root.Element(html + "body")!;
                var circle = Assert.Single(body.Descendants(XName.Get("circle", "http://www.w3.org/2000/svg")));
                Assert.Equal("fill:blue", (string)circle.Attribute("style"));
                if (simple)
                {
                    Assert.DoesNotContain(archive.Entries, e => e.Name.EndsWith(".ttf"));
                    Assert.DoesNotContain("font", css);
                    Assert.DoesNotContain("color", css);
                    Assert.DoesNotContain("background", css);
                    Assert.Contains("max-width: 100%", css);
                    Assert.DoesNotContain(body.Descendants(), n => n.Name.LocalName is "style" or "link" or "font");
                    Assert.DoesNotContain(body.Descendants().Attributes(), a => a.Name.LocalName is "face" or "bgcolor" or "color" or "size");
                    Assert.Equal("text-align: right", Assert.Single(body.Descendants().Where(n => n.Name.Namespace == html).Attributes("style")).Value);
                }
                else
                {
                    Assert.Contains("color: #000;", css);
                    Assert.DoesNotContain("#444", css);
                    Assert.Contains(archive.Entries, e => e.Name == "Roboto-Regular.ttf");
                    Assert.Contains("font-family: Roboto", css);
                    Assert.Equal("#777", (string)Assert.Single(body.Descendants(html + "font")).Attribute("color"));
                }
            }
        }
        finally { directory.Delete(recursive: true); }
    }
}
