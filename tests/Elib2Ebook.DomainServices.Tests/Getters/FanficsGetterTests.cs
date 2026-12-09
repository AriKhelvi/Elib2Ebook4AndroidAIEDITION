using System.IO.Compression;
using System.Net;
using System.Text;
using System.Xml.Linq;
using Elib2Ebook.DomainServices.Builders;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.Fanfics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class FanficsGetterTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "fanfics-test-" + Guid.NewGuid().ToString("N"));

    // Структура публичных fic252326/fic241539 проверена 05.12.2026. Все имена и тексты искусственные.
    // Пустой div-якорь + несколько соседних абзацев + обратная ссылка — существенная часть контракта.
    private const string Card = """
        <div class="FicHead"><h1>Тестовая книга<span class="gen">(джен)</span></h1>
        <div class="FicHead_withcover"><div class="tr"><div class="title">Автор:</div>
        <div class="content"><a class="user" href="/user17">Автор</a></div></div></div>
        <div class="summary_text_fic3"><div id="summary_123">Описание</div></div>
        <div class="FicContentsChapterName"><a href="/read.php?id=123&amp;chapter=0#start_read">Первая</a></div>
        <div class="FicContentsChapterName"><a href="/read.php?id=123&amp;chapter=1#start_read">Вторая</a></div></div>
        """;
    private const string Chapter = """
        <div class="ReadContent"><h2>Первая</h2><div class="chapter activeurl" id="c0">
        <p>Перед картинкой</p><img src="/images/illustration.png"><p>После картинки</p>
        <p>Ссылка<sup><a id="c0note1" class="note_link" href="#c0note1desc">1</a></sup>.
        Ещё ссылка<sup><a id="c0note1again" class="note_link" href="#c0note1desc">1</a></sup>.</p>
        <hr class="notes"><div id="c0note1desc"></div>
        <p class="fict">Первый абзац примечания с <em>курсивом</em>.</p>
        <p class="fict">Второй абзац примечания.</p>
        <p class="fict"><a class="normal_link note_link_r" href="#c0note1">Вернуться к тексту</a></p><br>
        </div></div><div id="Comments">ПОСТОРОННИЙ КОММЕНТАРИЙ</div>
        """;
    private const string SecondChapter = "<div class='ReadContent'><h2>Вторая</h2><div class='chapter' id='c1'><p>Вторая глава.</p></div></div>";

    [Theory]
    [InlineData("fb2", false)]
    [InlineData("epub", false)]
    [InlineData("fb2", true)]
    [InlineData("epub", true)]
    public async Task CardWithoutCoverKeepsAuthorAndTextInFinishedBook(string format, bool translation)
    {
        // fic42488: строки автора находятся прямо в FicHead, обёртки FicHead_withcover нет.
        var card = Card.Replace("<div class=\"FicHead_withcover\">", "")
            .Replace("</a></div></div></div>", "</a></div></div>");
        if (translation)
            card = card.Replace("Автор:", "Переводчик:")
                + "<table id='translation_info'><tr><td class='first'>Автор:</td><td class='second'>Автор оригинала</td></tr></table>";
        // Метаданные другой карточки/комментария не должны заменять автора основной книги.
        card += "<div class='FicHead'><div class='tr'><div class='title'>Автор:</div><div class='content'><a class='user' href='/user99'>Посторонний</a></div></div></div>";
        var options = new Options { NoImage = true, Start = 2, End = 2, SavePath = _directory, BookNamePattern = "{Book.Title}", Format = [format] };
        var requests = new List<string>();
        using var config = AfAuditSupport.Config(Handler(requests, card: card), options);
        using var getter = new FanficsGetter(config);
        using var book = await getter.Get(new Uri("https://fanfics.me/read.php?id=123"));
        Assert.Equal(translation ? "Автор оригинала" : "Автор", book.Author.Name);
        Assert.Empty(book.CoAuthors);
        Assert.Equal("Вторая", Assert.Single(book.Chapters).Title);
        BuilderBase builder = format == "fb2" ? new Fb2Builder(options, NullLogger.Instance) : new EpubBuilder(options, NullLogger.Instance);
        await builder.Build(book);
        var file = Assert.Single(Directory.GetFiles(_directory, "*." + format));
        if (format == "fb2")
            Assert.Contains("Вторая глава.", XDocument.Load(file).Root!.Value);
        else
        {
            using var archive = ZipFile.OpenRead(file);
            var html = string.Join("\n", archive.Entries.Where(entry => entry.Name.EndsWith(".html") || entry.Name.EndsWith(".xhtml")).Select(entry =>
            {
                using var reader = new StreamReader(entry.Open());
                return reader.ReadToEnd();
            }));
            Assert.Contains("Вторая глава.", html);
        }
        Assert.Equal(["/fic123", "/read.php?id=123&chapter=1"], requests);
    }

    [Fact]
    public async Task MissingAuthorCannotBeTakenFromAnotherCard()
    {
        var card = Card.Replace("Автор:", "Бета:")
            + "<div class='FicHead'><div class='tr'><div class='title'>Автор:</div><div class='content'><a class='user' href='/user99'>Посторонний</a></div></div></div>";
        var requests = new List<string>();
        using var config = AfAuditSupport.Config(Handler(requests, card: card), new Options { NoImage = true });
        using var getter = new FanficsGetter(config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri("https://fanfics.me/fic123")));
        Assert.Contains("не вернул автора", error.Message);
        Assert.Single(requests);
    }

    [Fact]
    public async Task AudioLinkExplainsUnsupportedFormatWithoutDownloadingTextInstead()
    {
        var requests = new List<string>();
        using var config = AfAuditSupport.Config(Handler(requests), new Options { NoImage = true });
        using var getter = new FanficsGetter(config);
        var error = await Assert.ThrowsAsync<NotSupportedException>(() => getter.Get(new Uri("https://fanfics.me/fic123/audio")));
        Assert.Contains("аудиокниг", error.Message);
        Assert.Contains("https://fanfics.me/fic123", error.Message);
        Assert.Empty(requests);
    }

    [Fact]
    public async Task AudioButtonsInTextTocDoNotBecomeChaptersOrNetworkRequests()
    {
        var card = Card.Replace("<div class=\"FicContentsChapterName\">", "<div class=\"FicContentsChapterName\"><div class='af_load'><a href='/fic123/audio'><img src='/play_audio.png'></a></div>");
        var requests = new List<string>();
        using var config = AfAuditSupport.Config(Handler(requests, card: card), new Options { NoImage = true });
        using var getter = new FanficsGetter(config);
        using var book = await getter.Get(new Uri("https://fanfics.me/fic123"));
        Assert.Equal(["Первая", "Вторая"], book.Chapters.Select(chapter => chapter.Title));
        Assert.Equal(["/fic123", "/read.php?id=123&chapter=0", "/read.php?id=123&chapter=1"], requests);
    }

    [Theory]
    [InlineData("<div class='af_load'><a href='/fic123/audio'>Слушать</a></div>")]
    [InlineData("<a href='/read.php?id=123&amp;chapter=2'>Третья</a><a href='/read.php?id=123&amp;chapter=3'>Четвёртая</a>")]
    public async Task IncompleteTextTocRowCannotBeSilentlySkipped(string row)
    {
        var requests = new List<string>();
        using var config = AfAuditSupport.Config(Handler(requests, card: Card + "<div class='FicContentsChapterName'>" + row + "</div>"), new Options { NoImage = true });
        using var getter = new FanficsGetter(config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri("https://fanfics.me/fic123")));
        Assert.Contains("адрес текстовой главы", error.Message);
        Assert.Single(requests);
    }

    [Theory]
    [InlineData("fb2", false)]
    [InlineData("fb2", true)]
    [InlineData("epub", false)]
    [InlineData("epub", true)]
    public async Task RealStructureProducesFinishedBookWithImagesAndMultiParagraphFootnotes(string format, bool noImages)
    {
        var requests = new List<string>();
        var options = new Options { NoImage = noImages, SavePath = _directory, BookNamePattern = "{Book.Title}", Format = [format] };
        using var config = AfAuditSupport.Config(Handler(requests), options);
        using var getter = new FanficsGetter(config);
        using var book = await getter.Get(new Uri("https://fanfics.me/fic123"));
        Assert.Equal("Тестовая книга", book.Title);
        Assert.Equal("Автор", book.Author.Name);
        var chapters = book.Chapters.ToList();
        Assert.Equal(2, chapters.Count);
        Assert.Contains("Второй абзац примечания", chapters[0].Content);
        Assert.Contains("doc-footnote", chapters[0].Content);
        Assert.DoesNotContain("ПОСТОРОННИЙ", chapters[0].Content);
        Assert.Equal(noImages ? 0 : 1, chapters[0].Images.Count());
        if (!noImages)
        {
            var text = chapters[0].Content;
            Assert.True(text.IndexOf("Перед картинкой", StringComparison.Ordinal) < text.IndexOf("<img", StringComparison.Ordinal));
            Assert.True(text.IndexOf("<img", StringComparison.Ordinal) < text.IndexOf("После картинки", StringComparison.Ordinal));
        }
        BuilderBase builder = format == "fb2" ? new Fb2Builder(options, NullLogger.Instance) : new EpubBuilder(options, NullLogger.Instance);
        await builder.Build(book);
        var file = Assert.Single(Directory.GetFiles(_directory, "*." + format));
        if (format == "fb2")
        {
            var document = XDocument.Load(file);
            XNamespace fb = "http://www.gribuser.ru/xml/fictionbook/2.0";
            XNamespace link = "http://www.w3.org/1999/xlink";
            var notes = Assert.Single(document.Root!.Elements(fb + "body"), body => (string)body.Attribute("name") == "notes");
            Assert.Contains("Первый абзац примечания", notes.Value);
            Assert.Contains("Второй абзац примечания", notes.Value);
            Assert.Equal(2, document.Descendants(fb + "a").Count(a => (string)a.Attribute("type") == "note"));
            foreach (var noteLink in document.Descendants(fb + "a").Where(a => (string)a.Attribute("type") == "note"))
                Assert.Contains(notes.Descendants(), node => "#" + (string)node.Attribute("id") == (string)noteLink.Attribute(link + "href"));
            Assert.Equal(noImages ? 0 : 1, document.Descendants(fb + "binary").Count());
        }
        else
        {
            using var archive = ZipFile.OpenRead(file);
            var html = string.Join("\n", archive.Entries.Where(entry => entry.Name.EndsWith(".html") || entry.Name.EndsWith(".xhtml"))
                .Select(entry => { using var reader = new StreamReader(entry.Open()); return reader.ReadToEnd(); }));
            Assert.Contains("doc-noteref", html);
            Assert.Contains("doc-footnote", html);
            Assert.Contains("doc-backlink", html);
            Assert.Contains("Второй абзац примечания", html);
            Assert.DoesNotContain("ПОСТОРОННИЙ", html);
            Assert.Equal(noImages ? 0 : 1, archive.Entries.Count(entry => entry.Name.EndsWith(".png")));
        }
        Assert.Equal(noImages ? 3 : 4, requests.Count);
        Assert.Equal("/fic123", requests[0]);
        Assert.Equal("/read.php?id=123&chapter=1", requests[^1]);
    }

    [Fact]
    public async Task ReaderLinkAndRangeDoNotDownloadOtherChapters()
    {
        var requests = new List<string>();
        using var config = AfAuditSupport.Config(Handler(requests), new Options { Start = 2, End = 2, NoImage = true });
        using var getter = new FanficsGetter(config);
        using var book = await getter.Get(new Uri("https://fanfics.me/read.php?id=123&chapter=1#start_read"));
        Assert.Equal("Вторая", Assert.Single(book.Chapters).Title);
        Assert.Equal(["/fic123", "/read.php?id=123&chapter=1"], requests);
    }

    [Fact]
    public async Task PreviewReusesCardAndDoesNotRequestText()
    {
        var requests = new List<string>();
        var options = new Options { NoChapters = true, NoImage = true, Start = 2, End = 2 };
        using var config = AfAuditSupport.Config(Handler(requests), options);
        using var getter = new FanficsGetter(config);
        using var preview = await getter.Get(new Uri("https://fanfics.me/fic123"));
        Assert.Empty(preview.Chapters);
        Assert.Single(requests);
        options.NoChapters = false;
        using var book = await getter.Get(new Uri("https://fanfics.me/fic123"));
        Assert.Equal(2, requests.Count);
        Assert.Single(book.Chapters);
    }

    [Theory]
    [InlineData("<form>Войдите на сайт</form>")]
    [InlineData("<div class='ReadContent'><div class='chapter' id='c99'><p>Чужая глава</p></div></div>")]
    [InlineData("<div class='ReadContent'><div class='chapter' id='c0'> </div></div>")]
    [InlineData("<div class='ReadContent'><div class='chapter' id='c0'><p>Текст <a class='note_link' id='r' href='#missing'>1</a></p></div></div>")]
    [InlineData("<div class='ReadContent'><div class='chapter' id='c0'><p>Текст <a class='note_link' id='r' href='#n'>1</a></p><div id='n'></div><p>Оборванное примечание</p></div></div>")]
    public async Task MissingOrIncompleteChapterFailsBeforeNextChapter(string chapter)
    {
        var requests = new List<string>();
        using var config = AfAuditSupport.Config(Handler(requests, chapter: chapter), new Options { NoImage = true });
        using var getter = new FanficsGetter(config);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri("https://fanfics.me/fic123")));
        Assert.Contains("Неполная книга", error.Message);
        Assert.Equal(2, requests.Count);
    }

    [Theory]
    [InlineData("chapter=1", "chapter=3")]
    [InlineData("chapter=1", "chapter=0")]
    [InlineData("id=123&amp;chapter=1", "id=999&amp;chapter=1")]
    public async Task InvalidTocCannotSilentlyProducePartialBook(string oldValue, string newValue)
    {
        var requests = new List<string>();
        using var config = AfAuditSupport.Config(Handler(requests, card: Card.Replace(oldValue, newValue)), new Options { NoImage = true });
        using var getter = new FanficsGetter(config);
        await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri("https://fanfics.me/fic123")));
        Assert.Single(requests);
    }

    [Fact]
    public async Task ServerRefusalRetainsStatusAndDoesNotRetry()
    {
        var requests = new List<string>();
        using var config = AfAuditSupport.Config(new AfAuditSupport.Handler(request =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            return request.RequestUri.AbsolutePath == "/fic123" ? Html(Card) : new HttpResponseMessage(HttpStatusCode.Forbidden);
        }), new Options { NoImage = true });
        using var getter = new FanficsGetter(config);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => getter.Get(new Uri("https://fanfics.me/fic123")));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.Equal(2, requests.Count);
    }

    private static AfAuditSupport.Handler Handler(List<string> requests, string card = Card, string chapter = Chapter)
        => new(request =>
        {
            var path = request.RequestUri!.PathAndQuery;
            requests.Add(path);
            if (path == "/images/illustration.png")
            {
                Assert.Equal("https://fanfics.me/fic123", request.Headers.Referrer?.AbsoluteUri);
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jWl8AAAAASUVORK5CYII="))
                };
                response.Content.Headers.ContentType = new("image/png");
                return response;
            }
            return path switch
            {
                "/fic123" => Html(card),
                "/read.php?id=123&chapter=0" => Html(chapter),
                "/read.php?id=123&chapter=1" => Html(SecondChapter),
                _ => throw new InvalidOperationException("Неожиданный запрос фикстуры: " + path)
            };
        });

    private static HttpResponseMessage Html(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/html") };

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
