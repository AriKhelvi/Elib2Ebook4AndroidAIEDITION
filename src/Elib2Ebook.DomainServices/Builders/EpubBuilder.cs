using Elib2Ebook.Domain.Book;
using System.Net;
using System.Text;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Misc;
using EpubSharp;
using EpubSharp.Format;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.DomainServices.Builders;

public class EpubBuilder(Options options, ILogger logger) : BuilderBase(options, logger)
{
    protected override string Extension => "epub";

    private static HtmlDocument ParseContent(string html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);
        return document;
    }

    // В текст с сайта могут попасть собственные цвета, фон и шрифты.
    // Сохраняем разметку главы, включая якоря, выделение и выравнивание стихов.
    private static void SimplifyTextStyles(HtmlNode root)
    {
        var styled = root.Descendants().Where(n => n.NodeType == HtmlNodeType.Element &&
            (n.HasAttributes || n.Name is "style" or "link" or "basefont" or "font"));
        foreach (var node in styled.ToArray())
        {
            // У встроенных иллюстраций и формул цвета и размеры могут быть частью изображения.
            if (node.AncestorsAndSelf().Any(n => n.Name is "svg" or "math")) continue;
            if (node.Name is "style" or "link" or "basefont")
            {
                ChapterContentCleaner.RemoveNodePreservingAnchors(node);
                continue;
            }
            if (node.Name == "font")
            {
                node.Name = "span";
                node.Attributes.Remove("size");
                node.Attributes.Remove("face");
            }
            node.Attributes.Remove("color");
            node.Attributes.Remove("bgcolor");
            node.Attributes.Remove("background");
            // Размер встроенного значка или формулы может быть задан только в style.
            if (node.Name == "img" || node.Attributes["style"] is not { } style) continue;
            var kept = style.Value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(declaration => declaration.Split(':', 2)[0].Trim().ToLowerInvariant() is
                    "text-align" or "font-style" or "font-weight" or "text-decoration" or
                    "vertical-align" or "white-space" or "display" or "visibility");
            var value = string.Join("; ", kept);
            if (value.Length == 0) style.Remove();
            else style.Value = value;
        }
    }

    /// <summary>
    /// Создание Xhtml документа из кода части
    /// </summary>
    /// <param name="pattern">Шаблон части</param>
    /// <param name="title">Заголовок части</param>
    /// <param name="contentHtml">HTML содержимого главы</param>
    /// <returns></returns>
    private static string ApplyPattern(string pattern, string title, string contentHtml)
    {
        // Content уже содержит HTML. Декодирование до разбора повреждает буквальные теги.
        var document = pattern.Replace("{title}", WebUtility.HtmlEncode(CleanXmlText(title).ReplaceNewLine()))
            .Replace("{body}", CleanXmlText(contentHtml)).AsXHtmlDoc();
        // XmlWriter сам экранирует значения. Декодируем сущности только в готовых узлах,
        // без повторного разбора: буквальный <script> остаётся текстом, а не элементом.
        foreach (var node in document.DocumentNode.DescendantsAndSelf())
        {
            if (node is HtmlTextNode text) text.Text = CleanXmlText(WebUtility.HtmlDecode(text.Text));
            foreach (var attribute in node.Attributes)
                attribute.Value = CleanXmlText(WebUtility.HtmlDecode(attribute.Value));
        }
        return document.AsString();
    }

    private static string CleanXmlText(string text)
    {
        // Удаляем только запрещённые XML-символы, сохраняя & в HTML-сущностях и целые emoji.
        var result = new StringBuilder();
        foreach (var rune in (text ?? string.Empty).EnumerateRunes())
            if (rune.Value is 0x9 or 0xA or 0xD or >= 0x20 and <= 0xD7FF
                or >= 0xE000 and <= 0xFFFD or >= 0x10000 and <= 0x10FFFF)
                result.Append(rune.ToString());
        return result.ToString();
    }

    /// <summary>
    /// Добавление внешних файлов
    /// </summary>
    /// <param name="directory">Путь к директории с файлами</param>
    /// <param name="searchPattern">Шаблон поиска файлов</param>
    /// <returns></returns>
    private static void WithFiles(EpubWriter writer, string directory, string searchPattern)
    {
        foreach (var file in FileProvider.Instance.GetFiles(directory, searchPattern))
        {
            var fileName = Path.GetFileName(file.Name);
            var type = file.Name.EndsWith(".ttf") ? EpubContentType.FontTruetype :
                file.Name.EndsWith(".css") ? EpubContentType.Css : throw new Exception($"Неизвестный тип файла {fileName}");

            writer.AddFile(fileName, file.ReadAllBytes(), type);
        }
    }

    private static ImageFormat GetImageFormat(string path)
    {
        if (path.EndsWith(".jpg", StringComparison.InvariantCultureIgnoreCase))
        {
            return ImageFormat.Jpeg;
        }

        if (path.EndsWith(".gif", StringComparison.InvariantCultureIgnoreCase))
        {
            return ImageFormat.Gif;
        }

        if (path.EndsWith(".png", StringComparison.InvariantCultureIgnoreCase))
        {
            return ImageFormat.Png;
        }

        if (path.EndsWith(".webp", StringComparison.InvariantCultureIgnoreCase))
        {
            return ImageFormat.Webp;
        }

        if (path.EndsWith(".avif", StringComparison.InvariantCultureIgnoreCase))
        {
            return ImageFormat.Avif;
        }

        if (path.EndsWith(".jxl", StringComparison.InvariantCultureIgnoreCase))
        {
            return ImageFormat.Jxl;
        }

        return path.EndsWith(".svg", StringComparison.InvariantCultureIgnoreCase) ? ImageFormat.Svg : ImageFormat.Jpeg;
    }

    private void Write(Book book, EpubWriter writer, List<TempFile> images)
    {
        writer.AddAuthor(book.Author.Name);

        foreach (var coAuthor in book.CoAuthors)
        {
            writer.AddAuthor(coAuthor.Name);
        }

        writer.SetTitle(book.Title);

        if (book.Cover != null)
        {
            writer.SetCover(book.Cover.Content, GetImageFormat(book.Cover.FullName));
        }

        if (!string.IsNullOrWhiteSpace(book.Annotation))
        {
            writer.AddDescription(book.Annotation.AsHtmlDoc().DocumentNode.GetText());
        }

        if (book.Seria != null)
        {
            writer.AddCollection(book.Seria.Name, book.Seria.Number);
        }

        var pattern = FileProvider.Instance.ReadAllText($"{Options.ResourcesPath}/ChapterPattern.xhtml");
        var chapters = BookFootnotes.Prepare(book.Chapters).Where(c => c.IsValid).Select((chapter, index) => new
        {
            Chapter = chapter, Id = $"chapter-{index + 1}"
        }).ToArray();
        // Держим DOM только одной главы: большие книги не должны одновременно занимать память всеми деревьями.
        var anchorFiles = chapters.SelectMany(item => ParseContent(item.Chapter.Content).DocumentNode.DescendantsAndSelf()
                .SelectMany(node => node.Attributes.Where(attribute => attribute.Name == "id" || node.Name == "a" && attribute.Name == "name"))
                .Select(attribute => (Anchor: WebUtility.HtmlDecode(attribute.Value), File: item.Id + ".html")))
            .GroupBy(item => item.Anchor, StringComparer.Ordinal)
            .Where(group => group.Select(item => item.File).Distinct().Count() == 1)
            .ToDictionary(group => group.Key, group => group.First().File, StringComparer.Ordinal);
        foreach (var item in chapters)
        {
            var chapter = item.Chapter;
            var document = ParseContent(chapter.Content);
            if (Options.SimpleEpub) SimplifyTextStyles(document.DocumentNode);
            foreach (var note in document.DocumentNode.Descendants().Where(BookFootnotes.IsNote))
                if (note.Name is "div" or "section") note.Name = "aside";
            foreach (var image in chapter.Images)
            {
                writer.AddFile(image.FullName, [], GetImageFormat(image.FullName).ToEpubContentType());
                images.Add(image);
            }

            // FB2 использует общие якоря книги; в EPUB они должны указывать на файл нужной главы.
            foreach (var node in document.DocumentNode.DescendantsAndSelf())
            {
                var href = node.Attributes["href"];
                var value = WebUtility.HtmlDecode(href?.Value);
                if (value?.StartsWith('#') == true && anchorFiles.TryGetValue(Uri.UnescapeDataString(value[1..]), out var target)
                    && target != item.Id + ".html") href.Value = target + value;
            }
            writer.AddChapter(chapter.Title.HtmlDecode().ReplaceNewLine().RemoveInvalidChars(),
                ApplyPattern(pattern, chapter.Title, document.DocumentNode.InnerHtml), item.Id);
        }

        if (!Options.SimpleEpub) WithFiles(writer, Options.ResourcesPath, "*.ttf");
        WithFiles(writer, Options.SimpleEpub ? $"{Options.ResourcesPath}/Simple" : Options.ResourcesPath, "*.css");
    }

    protected override async Task BuildInternal(Book book, string fileName)
    {
        // Сборщик можно использовать повторно, в том числе после ошибки. Book владеет TempFile;
        // локальный writer заимствует их только до окончания этой сборки и ничего не удаляет.
        var writer = new EpubWriter();
        var images = new List<TempFile>();
        Write(book, writer, images);
        await writer.Write(fileName, images.Select(image => new FileMeta(image.FullName, image.FilePath)));
        await EpubGenreMetadata.WriteAsync(fileName, book.Genres);
    }
}
