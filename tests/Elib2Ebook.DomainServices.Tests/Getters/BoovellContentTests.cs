using System.Net;
using System.Security.Cryptography;
using System.Text;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.Boovel;
using HtmlAgilityPack;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public class BoovellContentTests
{
    [Fact]
    public async Task ConfirmedHiddenNodesAreRemovedButAuthorWordsAndUnrecognizedStylesRemain()
    {
        const string content = "<p><boovell>Текст: автор сказал читайте эту книгу.</boovell>" +
            "<span style='position:absolute;left:-9999px;top:-9999px;width:0;height:0;overflow:hidden;'>служебный1</span>" +
            "<span style='font-size:0px;line-height:0;position:absolute;opacity:0;pointer-events:none;'>служебный2</span>" +
            "<span style='clip-path:inset(50%);position:absolute;width:0;height:0;opacity:0;'>служебный3</span>" +
            "<span style='display:inline-block;max-width:0;max-height:0;overflow:hidden;opacity:0;'>служебный4</span>" +
            "<span style='font-size:12px'>Читайте автора</span></p>";
        using var getter = Getter(Encrypt(content));
        var doc = await Chapter(getter);
        Assert.Contains("Текст: автор сказал читайте эту книгу.", doc.DocumentNode.InnerText);
        Assert.Contains("Читайте автора", doc.DocumentNode.InnerText);
        Assert.DoesNotContain("служебный", doc.DocumentNode.InnerText);
        Assert.DoesNotContain("boovell", doc.DocumentNode.InnerHtml);
    }

    [Theory]
    [InlineData("<html></html>", "не вернул содержимое")]
    [InlineData("<body data-post-id='1'><div id='chapter-content'>broken</div></body>", "повреждённое")]
    [InlineData("<body data-post-id='1'><div id='chapter-content'>AA==</div></body>", "неполное")]
    public async Task MissingOrCorruptedPayloadHasActionableFailure(string html, string expected)
    {
        using var getter = Getter(html);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Chapter(getter));
        Assert.Contains(expected, error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AuthorizationNoticeIsRejectedBeforeOrAfterDecoding(bool encoded)
    {
        const string notice = "<section id='chapter-content'><div class='need_auth'>БЕСПЛАТНО только для авторизованных пользователей <a href='/login/'>Авторизоваться</a></div></section>";
        using var getter = Getter(encoded ? Encrypt(notice) : "<body data-post-id='116'>" + notice + "</body>");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Chapter(getter));
        Assert.Contains("требует вход", error.Message);
        Assert.Contains("Неполная книга не будет сохранена", error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task GuestStopsAtChapter116WithoutReturning115ChaptersAsWholeBook()
    {
        var requests = new List<string>();
        var available = Encrypt("<p>Синтетический текст доступной главы.</p>");
        var handler = new AfAuditSupport.Handler(request =>
        {
            var path = request.RequestUri.AbsolutePath;
            requests.Add(path);
            var html = path == "/story/test" ? Toc(117)
                : path == "/story/test/chapter-116/" ? "<section id='chapter-content'><div class='need_auth'>Авторизоваться</div></section>" : available;
            return new(HttpStatusCode.OK) { Content = new StringContent(html) };
        });
        using var config = AfAuditSupport.Config(handler, new Options { NoImage = true });
        using var getter = new BoovelGetter(config);
        await getter.Authorize();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri("https://boovell.ru/story/test/")));
        Assert.Contains("требует вход", error.Message);
        Assert.Equal(117, requests.Count); // Карточка + 115 доступных + закрытая 116-я; 117-ю не запрашиваем.
        Assert.Equal("/story/test/chapter-116/", requests[^1]);
        Assert.DoesNotContain(requests, path => path.Contains("login", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExplicitAvailableRangeRemainsDownloadableAsGuest()
    {
        var requests = new List<string>();
        using var config = AfAuditSupport.Config(new AfAuditSupport.Handler(request =>
        {
            var path = request.RequestUri.AbsolutePath;
            requests.Add(path);
            Assert.NotEqual("/story/test/chapter-3/", path);
            return new(HttpStatusCode.OK) { Content = new StringContent(path == "/story/test" ? Toc(3) : Encrypt("<p>Доступный текст.</p>")) };
        }), new Options { NoImage = true, Start = 1, End = 2 });
        using var getter = new BoovelGetter(config);
        await getter.Authorize();
        using var book = await getter.Get(new Uri("https://boovell.ru/story/test/"));
        Assert.Equal(2, book.Chapters.Count());
        Assert.Equal(["/story/test", "/story/test/chapter-1/", "/story/test/chapter-2/"], requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<p> </p>")]
    [InlineData("<p>&nbsp;<br> </p>")]
    [InlineData("<span style='position:absolute;left:-9999px;top:-9999px;width:0;height:0;overflow:hidden;'>служебное</span>")]
    public async Task EmptyDecodedChapterCannotBecomeSuccessfulBook(string content)
    {
        using var getter = Getter(Encrypt(content));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Chapter(getter));
        Assert.Contains("пустую главу", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingOnlyImageInSecondChapterDoesNotReturnPartialBook(bool noImage)
    {
        var requests = new List<string>();
        using var config = AfAuditSupport.Config(new AfAuditSupport.Handler(request =>
        {
            var path = request.RequestUri.AbsolutePath;
            requests.Add(path);
            if (path == "/images/second.png") return new(HttpStatusCode.Forbidden);
            var html = path switch
            {
                "/story/test" => Toc(3),
                "/story/test/chapter-1/" => Encrypt("<p>Полный текст первой главы.</p>"),
                "/story/test/chapter-2/" => Encrypt("<img src='/images/second.png'>"),
                _ => throw new InvalidOperationException("Неожиданный запрос после пустой главы")
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(html) };
        }), new Options { NoImage = noImage });
        using var getter = new BoovelGetter(config);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => getter.Get(new Uri("https://boovell.ru/story/test/")));

        Assert.Contains("пустую главу", error.Message);
        Assert.Contains("Неполная книга не будет сохранена", error.Message);
        Assert.DoesNotContain("/story/test/chapter-3/", requests);
        Assert.Equal(!noImage, requests.Contains("/images/second.png"));
    }

    [Fact]
    public async Task AuthorizationWordsInStoryDoNotDiscardAuthorText()
    {
        const string text = "<p>Герой прочитал: БЕСПЛАТНО только для авторизованных пользователей. Авторизоваться.</p>";
        using var getter = Getter(Encrypt(text));
        Assert.Equal(text, (await Chapter(getter)).DocumentNode.InnerHtml);
    }

    private static string Toc(int count) => "<h1 class='story__identity-title'>Книга</h1>" + string.Concat(Enumerable.Range(1, count)
        .Select(number => $"<a class='chapter-group__list-item-link' href='/story/test/chapter-{number}/'>Глава {number}</a>"));

    private static BoovelGetter Getter(string html)
        => new(AfAuditSupport.Config(new AfAuditSupport.Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html) })));
    private static Task<HtmlDocument> Chapter(BoovelGetter getter)
        => AfAuditSupport.Invoke<HtmlDocument>(getter, "GetChapter", new UrlChapter(new Uri("https://boovell.ru/story/test/chapter-1"), "Глава"));
    private static string Encrypt(string text)
    {
        using var aes = Aes.Create();
        aes.Key = SHA256.HashData(Encoding.UTF8.GetBytes("1skajldayzonePVPkruto0"));
        aes.GenerateIV();
        using var encryptor = aes.CreateEncryptor();
        var bytes = Encoding.UTF8.GetBytes(text);
        var payload = aes.IV.Concat(encryptor.TransformFinalBlock(bytes, 0, bytes.Length)).ToArray();
        return "<body data-post-id='1'><section id='chapter-content'><div>" + Convert.ToBase64String(payload) + "</div></section></body>";
    }
}
