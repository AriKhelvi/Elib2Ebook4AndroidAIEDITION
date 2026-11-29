using System.Net;
using System.Security.Cryptography;
using System.Text;
using Elib2Ebook.Domain.Common;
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
