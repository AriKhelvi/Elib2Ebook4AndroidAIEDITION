using System.Net;
using Elib2Ebook.ExternalServices.Ficbook;
using HtmlAgilityPack;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class FicbookContentTests
{
    [Theory]
    [InlineData("<right>Эпиграф</right>")]
    [InlineData("<RIGHT onclick='steal()' style='background:url(https://example.test/)'>Эпиграф</RIGHT>")]
    public void RightAlignmentIsRecognizedWithoutOtherFormattingTags(string source)
    {
        var document = new HtmlDocument();
        document.LoadHtml(FicbookContent.ToHtml(source));

        var aligned = Assert.Single(document.DocumentNode.SelectNodes("//div[@style]"));
        Assert.Equal("text-align:right", aligned.GetAttributeValue("style", ""));
        Assert.Equal("Эпиграф", aligned.InnerText);
        Assert.Null(document.DocumentNode.SelectSingleNode("//right"));
        Assert.Equal("Эпиграф", WebUtility.HtmlDecode(document.DocumentNode.InnerText).Trim());
        Assert.All(document.DocumentNode.Descendants().SelectMany(node => node.Attributes),
            attribute => Assert.True(attribute.Name == "style" && attribute.Value == "text-align:right"));
    }

    [Fact]
    public void LiteralEscapedAndUnknownTagsRemainTextAlongsideReaderFormatting()
    {
        var document = new HtmlDocument();
        document.LoadHtml(FicbookContent.ToHtml("<right><i>Эпиграф</i></right>\n<tab>Основной текст\n"
            + "&lt;right&gt;пример&lt;/right&gt; &amp;lt;tab&amp;gt; <bright>буквально</bright>"));

        var text = WebUtility.HtmlDecode(document.DocumentNode.InnerText);
        Assert.Equal("Эпиграф", document.DocumentNode.SelectSingleNode("//div[@style]/i")?.InnerText);
        Assert.Contains(new string('\u00a0', 6) + "Основной текст", text);
        Assert.Contains("<right>пример</right> &lt;tab&gt; <bright>буквально</bright>", text);
        Assert.Equal(1, text.Split("<right>").Length - 1);
        Assert.Null(document.DocumentNode.SelectSingleNode("//right|//tab|//bright"));
    }
}
