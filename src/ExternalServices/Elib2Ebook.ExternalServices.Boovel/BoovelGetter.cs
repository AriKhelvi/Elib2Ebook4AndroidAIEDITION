using System.Security.Cryptography;
using System.Text;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.ExternalServices.Boovel;

public class BoovelGetter(BookGetterConfig config) : GetterBase(config)
{
    protected override Uri SystemUrl => new("https://boovell.ru/");

    public override Task Authorize()
        => WordPressAuthorization.AuthorizeAsync(Config, SystemUrl, "/login/", "Boovell");

    public override Task AuthorizeBrowserSession()
        => WordPressAuthorization.ValidateBrowserSessionAsync(Config, SystemUrl, "/login/", "Boovell");

    protected override string GetId(Uri url)
    {
        return url.GetSegment(2);
    }

    public override async Task<Book> Get(Uri url)
    {
        url = SystemUrl.MakeRelativeUri($"/story/{GetId(url)}");
        Config.Logger.LogInformation("Boovell: интервал запросов не меньше 15 секунд; большая задержка из настроек сохраняется. После HTTP 418/429 обращения приостанавливаются.");
        var doc = await Config.Client.GetHtmlDocWithTriesAsync(url);
        if (string.IsNullOrWhiteSpace(doc.GetTextBySelector("h1.story__identity-title")))
            throw new InvalidOperationException("Boovell не вернул карточку книги. Проверьте доступ на сайте; возможно, изменилась разметка.");

        var book = new Book(url)
        {
            Cover = await GetCover(doc, url),
            Chapters = await FillChapters(doc),
            Title = doc.GetTextBySelector("h1.story__identity-title"),
            Author = new Author("Boovell"),
            Annotation = doc.QuerySelector("section.story__summary")?.InnerHtml
        };

        return book;
    }

    private async Task<IEnumerable<Chapter>> FillChapters(HtmlDocument doc)
    {
        var result = new List<Chapter>();
        if (Config.Options.NoChapters)
        {
            return result;
        }

        foreach (var urlChapter in GetToc(doc))
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            Config.Logger.LogInformation($"Загружаю главу {urlChapter.Title.CoverQuotes()}");
            var chapter = new Chapter
            {
                Title = urlChapter.Title
            };

            var chapterDoc = await GetChapter(urlChapter);

            if (chapterDoc != null)
            {
                chapter.Images = await GetImages(chapterDoc, SystemUrl);
                EnsureChapterContent(chapterDoc);
                chapter.Content = chapterDoc.DocumentNode.InnerHtml;
            }

            result.Add(chapter);
        }

        return result;
    }

    private IEnumerable<UrlChapter> GetToc(HtmlDocument doc)
    {
        var result = doc
            .QuerySelectorAll("a.chapter-group__list-item-link[href]")
            .Select(a => new UrlChapter(SystemUrl.MakeRelativeUri(a.Attributes["href"].Value), a.GetText().ReplaceNewLine()))
            .ToList();

        if (result.Count == 0)
            throw new InvalidOperationException("Boovell не вернул оглавление книги. Пустая книга не будет сохранена.");

        return SliceToc(result, c => c.Title);
    }

    private async Task<HtmlDocument> GetChapter(UrlChapter urlChapter)
    {
        var doc = await Config.Client.GetHtmlDocWithTriesAsync(urlChapter.Url);
        EnsureChapterAccess(doc);
        var payload = doc.QuerySelector("#chapter-content")?.InnerText;
        var postId = doc.QuerySelector("body")?.GetAttributeValue("data-post-id", null);
        if (string.IsNullOrWhiteSpace(payload) || string.IsNullOrWhiteSpace(postId))
            throw new InvalidOperationException("Boovell не вернул содержимое главы. Проверьте доступ на сайте; возможно, изменилась разметка.");
        byte[] encoded;
        try { encoded = Convert.FromBase64String(payload); }
        catch (FormatException error) { throw new InvalidOperationException("Boovell вернул повреждённое содержимое главы.", error); }
        if (encoded.Length <= 16 || (encoded.Length - 16) % 16 != 0)
            throw new InvalidOperationException("Boovell вернул неполное содержимое главы.");
        var secret = postId + "skajldayzonePVPkruto0";

        var crypto = SHA256.HashData(Encoding.UTF8.GetBytes(secret).AsSpan(0, Encoding.UTF8.GetByteCount(secret)));
        using var aes = Aes.Create();

        const int IV_SHIFT = 16;

        aes.Key = crypto;
        aes.IV = encoded[..IV_SHIFT];

        using var decryptor = aes.CreateDecryptor();
        using var ms = new MemoryStream(encoded[IV_SHIFT..]);
        await using var cs = new CryptoStream(ms, decryptor, CryptoStreamMode.Read);

        using var output = new MemoryStream();
        await cs.CopyToAsync(output, Config.CancellationToken);

        var content = Encoding.UTF8.GetString(output.ToArray()).AsHtmlDoc();
        EnsureChapterAccess(content);
        RemoveHiddenServiceNodes(content);
        EnsureChapterContent(content);
        return content;
    }

    private static void EnsureChapterContent(HtmlDocument content)
    {
        // Проверяем повторно после GetImages: единственная картинка могла быть отключена
        // или недоступна. Пустая выбранная глава не должна исчезнуть из успешной книги.
        if (string.IsNullOrWhiteSpace(content.DocumentNode.GetText()) && content.QuerySelector("img[src]") == null)
            throw new InvalidOperationException("Boovell вернул пустую главу. Неполная книга не будет сохранена.");
    }

    private static void EnsureChapterAccess(HtmlDocument doc)
    {
        // Публичный ответ главы 116 от 03.12.2026: HTTP 200 и div.need_auth вместо Base64.
        // Не считаем эту страницу текстом и не пропускаем главу при сборке полной книги.
        if (doc.QuerySelector(".need_auth, #loginform") != null)
            throw new InvalidOperationException("Boovell требует вход для выбранной главы. Во вкладке «Сайты» войдите через встроенный браузер и нажмите «Перехватить токен». Неполная книга не будет сохранена.");
    }

    private static void RemoveHiddenServiceNodes(HtmlDocument doc)
    {
        // Четыре скрытых вставки подтверждены в HTML главы 29.11.2026.
        // Слова не анализируем: такой же текст в обычном абзаце принадлежит автору.
        string[] knownStyles =
        [
            "clip-path:inset(50%);position:absolute;width:0;height:0;opacity:0",
            "display:inline-block;max-width:0;max-height:0;overflow:hidden;opacity:0",
            "font-size:0px;line-height:0;position:absolute;opacity:0;pointer-events:none",
            "position:absolute;left:-9999px;top:-9999px;width:0;height:0;overflow:hidden"
        ];
        var signatures = knownStyles.Select(NormalizeStyle).ToHashSet(StringComparer.Ordinal);
        foreach (var node in doc.QuerySelectorAll("span[style]").ToArray())
            if (node.Attributes.Count == 1 && signatures.Contains(NormalizeStyle(node.GetAttributeValue("style", ""))))
                node.Remove();
        // Сайт оборачивает обычный текст в собственный тег; сам текст сохраняется полностью.
        foreach (var node in doc.QuerySelectorAll("boovell").ToArray())
        {
            foreach (var child in node.ChildNodes.ToArray()) node.ParentNode.InsertBefore(child, node);
            node.Remove();
        }
    }

    private static string NormalizeStyle(string style)
        => string.Join(';', style.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => string.Concat(part.Where(c => !char.IsWhiteSpace(c))).ToLowerInvariant()).OrderBy(part => part, StringComparer.Ordinal));

    private Task<TempFile> GetCover(HtmlDocument doc, Uri bookUri)
    {
        var imagePath = doc.QuerySelector("img.wp-post-image")?.Attributes["src"]?.Value;
        return !string.IsNullOrWhiteSpace(imagePath) ? SaveImage(bookUri.MakeRelativeUri(imagePath)) : Task.FromResult(default(TempFile));
    }
}
