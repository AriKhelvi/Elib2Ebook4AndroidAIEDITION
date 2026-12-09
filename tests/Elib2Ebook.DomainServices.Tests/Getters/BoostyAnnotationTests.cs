using System.IO.Compression;
using System.Net;
using System.Xml.Linq;
using Elib2Ebook.DomainServices.Builders;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.Boosty;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class BoostyAnnotationTests
{
    private const string First = "00000000-0000-0000-0000-000000000001";
    private const string Second = "00000000-0000-0000-0000-000000000002";
    private static readonly Uri Url = new($"https://boosty.to/test/posts/{First}");

    [Theory]
    [InlineData("fb2", false)]
    [InlineData("epub", false)]
    [InlineData("fb2", true)]
    [InlineData("epub", true)]
    public async Task PostExcerptDoesNotDuplicateChapterInFinishedBook(string format, bool followLinks)
    {
        // Структура двух присланных FB2: og:description содержал текст публикации,
        // который читалка повторно показывала перед главой как аннотацию.
        // Тексты синтетические; законные повторения внутри самой главы сохраняются.
        const string unique = "Уникальный текст первого поста";
        const string repeated = "Повторяемый автором абзац";
        const string second = "Текст второго поста";
        var firstPage = Page(First, "Глава 1",
            $"<p>{unique}</p><p>{repeated}</p><p>{repeated}</p><a href='/test/posts/{Second}'>Глава 2</a>",
            $"{unique} {repeated} {repeated}");
        var handler = new AfAuditSupport.Handler(request => Html(request.RequestUri == Url
            ? firstPage : Page(Second, "Глава 2", $"<p>{second}</p>", second)));
        var options = new Options { NoImage = true, BoostyFollowPostLinks = followLinks, BookNamePattern = "boosty" };
        using var config = AfAuditSupport.Config(handler, options);
        options.SavePath = Path.Combine(config.TempFolder.Path, "out");
        using var getter = new BoostyGetter(config);
        using var book = await getter.Get(Url);
        BuilderBase builder = format == "fb2"
            ? new Fb2Builder(options, NullLogger.Instance)
            : new EpubBuilder(options, NullLogger.Instance);

        await builder.Build(book);

        string readable;
        if (format == "fb2")
        {
            var document = XDocument.Load(Path.Combine(options.SavePath, "boosty.fb2"));
            Assert.DoesNotContain(document.Descendants(), node => node.Name.LocalName == "annotation");
            readable = document.Root!.Value;
        }
        else
        {
            using var archive = ZipFile.OpenRead(Path.Combine(options.SavePath, "boosty.epub"));
            var documents = archive.Entries.Where(entry => entry.FullName.EndsWith(".opf")
                    || entry.FullName.EndsWith(".html") || entry.FullName.EndsWith(".xhtml"))
                .Select(entry => { using var stream = entry.Open(); return XDocument.Load(stream); }).ToArray();
            XNamespace dc = "http://purl.org/dc/elements/1.1/";
            Assert.Empty(documents.SelectMany(document => document.Descendants(dc + "description")));
            readable = string.Concat(documents.Select(document => document.Root!.Value));
        }

        Assert.Equal(1, readable.Split(unique).Length - 1);
        Assert.Equal(2, readable.Split(repeated).Length - 1);
        Assert.Equal(followLinks ? 1 : 0, readable.Split(second).Length - 1);
        Assert.Equal(followLinks ? 2 : 1, book.Chapters.Count());
        Assert.Equal(followLinks ? 2 : 1, handler.Calls);
    }

    [Fact]
    public async Task PreviewDoesNotExposePostTextAsAnnotation()
    {
        using var getter = new BoostyGetter(AfAuditSupport.Config(new AfAuditSupport.Handler(_ =>
            Html(Page(First, "Глава", "<p>Текст главы</p>", "Текст главы")))));
        using var preview = await getter.GetPreview(Url);

        Assert.Null(preview.Annotation);
        Assert.Empty(preview.Chapters);
    }

    [Fact]
    public async Task BlogPreviewPreservesIndependentAuthorDescription()
    {
        using var getter = new BoostyGetter(AfAuditSupport.Config(new AfAuditSupport.Handler(_ => Html(
            "<h1>Автор</h1><div class='AboutAuthor_content_HprOc'><p>Настоящее описание блога</p></div>"))));
        using var preview = await getter.GetPreview(new Uri("https://boosty.to/test"));

        Assert.Equal("<p>Настоящее описание блога</p>", preview.Annotation);
    }

    private static string Page(string id, string title, string content, string excerpt)
        => $"<html><head><meta property='og:description' content='{WebUtility.HtmlEncode(excerpt)}'></head>"
           + $"<body><h1>Автор</h1><div data-post-id='{id}'><div data-test-id='COMMON_POST_POSTCONTENT:ROOT'>"
           + $"<article><h1 data-test-id='COMMON_POST_POSTCONTENT:TITLE'>{title}</h1>{content}</article></div></div></body></html>";

    private static HttpResponseMessage Html(string content)
        => new(HttpStatusCode.OK) { Content = new StringContent(content) };
}
