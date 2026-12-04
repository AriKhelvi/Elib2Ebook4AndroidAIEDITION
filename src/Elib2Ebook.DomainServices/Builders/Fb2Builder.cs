using System.Text;
using System.Xml;
using System.Xml.Linq;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Misc;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.DomainServices.Builders;

public class Fb2Builder : BuilderBase
{
    protected override string Extension => "fb2";

    private readonly XNamespace _ns = "http://www.gribuser.ru/xml/fictionbook/2.0";
    private readonly XNamespace _xlink = "http://www.w3.org/1999/xlink";

    private readonly XElement _description;
    private readonly XElement _titleInfo;
    private readonly XElement _body;
    private readonly XElement _notesBody;
    private readonly XElement _documentInfo;
    private readonly List<TempFile> _images = [];
    private readonly Dictionary<string, string> _anchorTargets = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ambiguousAnchors = new(StringComparer.Ordinal);
    private readonly List<(XElement Root, Dictionary<string, string> Targets)> _anchorScopes = [];
    private int _anchorNumber;
    private readonly HashSet<string> _noteTargets = new(StringComparer.Ordinal);
    private int _noteNumber;
    private const string ResolvedNoteAttribute = "data-e2e-fb2-resolved-noteref";

    private static readonly Dictionary<string, string> InlineTags = new()
    {
        ["strong"] = "strong", ["b"] = "strong",
        ["i"] = "emphasis", ["em"] = "emphasis", ["emphasis"] = "emphasis",
        ["del"] = "strikethrough", ["s"] = "strikethrough", ["strikethrough"] = "strikethrough",
        ["sub"] = "sub", ["sup"] = "sup", ["code"] = "code",
    };

    public Fb2Builder(Options options, ILogger logger) : base(options, logger)
    {
        _description = CreateXElement("description");
        _titleInfo = CreateXElement("title-info");
        _documentInfo = CreateXElement("document-info");
        _body = CreateXElement("body");
        _notesBody = new XElement(_ns + "body", new XAttribute("name", "notes"));
    }

    private XElement CreateXElement(string name)
    {
        return new XElement(_ns + name);
    }

    private XElement CreateAuthor(Author author)
    {
        var authorElem = CreateXElement("author");

        var name = CleanText(author?.Name ?? "Автор не указан");
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2)
        {
            var firstName = CreateXElement("first-name");
            firstName.Value = parts[0];
            authorElem.Add(firstName);

            var lastName = CreateXElement("last-name");
            lastName.Value = parts[1];
            authorElem.Add(lastName);
        }
        else
        {
            // Псевдоним не требует обязательной пары first-name / last-name.
            authorElem.Add(new XElement(_ns + "nickname", name));
        }

        if (author?.Url != null)
        {
            var homePageElem = CreateXElement("home-page");
            homePageElem.Value = author.Url.ToString();
            authorElem.Add(homePageElem);
        }

        return authorElem;
    }

    private XElement CreateTitle(string text)
    {
        var p = CreateXElement("p");
        p.Value = CleanText(text).ReplaceNewLine();

        var title = CreateXElement("title");

        title.Add(p);
        return title;
    }

    private static string ImageId(string fileName) => "image_" + XmlConvert.EncodeLocalName(fileName);

    private static async Task WriteBinary(XmlWriter writer, TempFile tempFile)
    {
        const int bufferSize = 1000;
        var buffer = new byte[bufferSize];
        int readBytes;

        await using var inputFile = tempFile.GetStream();
        await writer.WriteStartElementAsync(null, "binary", null);
        await writer.WriteAttributeStringAsync(null, "id", null, ImageId(tempFile.FullName));
        var imageType = tempFile.Extension.TrimStart('.').ToLowerInvariant() switch
        {
            "jpg" => "jpeg",
            "svg" => "svg+xml",
            var extension => extension,
        };
        await writer.WriteAttributeStringAsync(null, "content-type", null, "image/" + imageType);
        using var br = new BinaryReader(inputFile);

        do
        {
            readBytes = br.Read(buffer, 0, bufferSize);
            await writer.WriteBase64Async(buffer, 0, readBytes);
        } while (bufferSize <= readBytes);

        await writer.WriteEndElementAsync();
    }

    /// <summary>
    /// Добавление автора книги
    /// </summary>
    /// <param name="author">Автор</param>
    /// <returns></returns>
    private void AddAuthor(Author author)
    {
        var authorElem = CreateAuthor(author);
        _titleInfo.Add(authorElem);
        _documentInfo.Add(authorElem);
    }

    /// <summary>
    /// Добавление со-авторов книги
    /// </summary>
    /// <param name="coAuthors">Со-авторы</param>
    /// <returns></returns>
    private void AddCoAuthors(IEnumerable<Author> coAuthors)
    {
        foreach (var coAuthor in coAuthors)
        {
            var coAuthorElem = CreateAuthor(coAuthor);
            _titleInfo.Add(coAuthorElem);
            _documentInfo.Add(coAuthorElem);
        }
    }

    /// <summary>
    /// Указание названия книги
    /// </summary>
    /// <param name="title">Название книги</param>
    /// <returns></returns>
    private void WithTitle(string title)
    {
        var bookTitle = CreateXElement("book-title");
        bookTitle.Value = CleanText(title).ReplaceNewLine();

        _titleInfo.Add(bookTitle);
        _body.Add(CreateTitle(title));
    }

    /// <summary>
    /// Добавление обложки книги
    /// </summary>
    /// <param name="cover">Обложка</param>
    /// <returns></returns>
    private void WithCover(TempFile cover)
    {
        if (cover != null)
        {
            var coverPage = CreateXElement("coverpage");

            var imageElem = CreateXElement("image");
            imageElem.SetAttributeValue(_xlink + "href", "#" + ImageId(cover.FullName));

            coverPage.Add(imageElem);
            _titleInfo.Add(coverPage);
            _images.Add(cover);
        }
    }

    private void WithBookUrl(Uri url)
    {
        if (url != null)
        {
            var srcUrlElem = CreateXElement("src-url");
            srcUrlElem.Value = CleanText(url.ToString());
            _documentInfo.Add(srcUrlElem);
        }
    }

    private void WithAnnotation(string annotation)
    {
        if (!string.IsNullOrWhiteSpace(annotation))
        {
            _titleInfo.Add(CreateAnnotation(annotation));
        }
    }

    private XElement CreateAnnotation(string annotation)
    {
        var a = CreateXElement("annotation");

        var doc = new HtmlDocument();
        doc.LoadHtml(annotation);
        AppendFlow(a, doc.DocumentNode.ChildNodes);

        return a;
    }

    /// <summary>
    /// Добавление списка частей книги
    /// </summary>
    /// <param name="chapters">Список частей</param>
    /// <returns></returns>
    private void WithChapters(IEnumerable<Chapter> chapters)
    {
        var sources = BookFootnotes.Prepare(chapters).Where(chapter => chapter.IsValid).ToArray();
        var targets = new Dictionary<string, List<(int Scope, int Position, bool IsNote)>>(StringComparer.Ordinal);
        var references = new List<(int Scope, int Position, string Anchor, int[] Ancestors)>();
        for (var scope = 0; scope < sources.Length; scope++)
        {
            // Первый проход хранит только адреса якорей. DOM всей книги одновременно
            // не нужен, особенно для больших книг с множеством иллюстраций.
            var doc = new HtmlDocument();
            doc.LoadHtml(sources[scope].Content);
            var positions = doc.DocumentNode.Descendants().Select((node, index) => (node, index))
                .ToDictionary(item => item.node, item => item.index);
            var position = 0;
            foreach (var node in doc.DocumentNode.Descendants())
            {
                foreach (var anchor in HtmlAnchors(node))
                {
                    if (!targets.TryGetValue(anchor, out var items)) targets[anchor] = items = [];
                    items.Add((scope, position, BookFootnotes.IsNote(node)));
                }
                if (node.Name == "a" && BookFootnotes.IsReference(node))
                {
                    var href = HtmlEntity.DeEntitize(node.GetAttributeValue("href", ""));
                    if (href.StartsWith('#')) references.Add((scope, position, Uri.UnescapeDataString(href[1..]),
                        node.AncestorsAndSelf().Where(positions.ContainsKey).Select(parent => positions[parent]).ToArray()));
                }
                position++;
            }
        }
        var notes = sources.Select(_ => new HashSet<int>()).ToArray();
        var resolvedReferences = sources.Select(_ => new HashSet<int>()).ToArray();
        foreach (var reference in references)
        {
            if (!targets.TryGetValue(reference.Anchor, out var candidates)) continue;
            var local = candidates.Where(item => item.Scope == reference.Scope).ToArray();
            if (local.Length > 1 || local.Length == 0 && candidates.Count != 1) continue;
            var target = local.Length == 1 ? local[0] : candidates[0];
            if (target.Scope == reference.Scope && reference.Ancestors.Contains(target.Position)) continue;
            if (target.IsNote)
            {
                notes[target.Scope].Add(target.Position);
                resolvedReferences[reference.Scope].Add(reference.Position);
            }
        }

        for (var scope = 0; scope < sources.Length; scope++)
        {
            var chapter = sources[scope];
            var doc = new HtmlDocument();
            doc.LoadHtml(chapter.Content);
            var nodePosition = 0;
            foreach (var node in doc.DocumentNode.Descendants())
            {
                // Только проверенная ссылка может стать FB2 popup. Маркер нужен и после
                // клонирования вложенного примечания; исходная HTML-книга не изменяется.
                node.Attributes.Remove(ResolvedNoteAttribute);
                if (resolvedReferences[scope].Contains(nodePosition)) node.SetAttributeValue(ResolvedNoteAttribute, "1");
                nodePosition++;
            }
            var section = CreateXElement("section");
            section.Add(CreateTitle(chapter.Title));
            var anchors = new Dictionary<string, string>(StringComparer.Ordinal);
            _anchorScopes.Add((section, anchors));
            // Вложенные примечания отделяем изнутри наружу, чтобы ни один текст не попал
            // сразу в две секции. Исходный порядок примечаний при этом сохраняется.
            var orderedNotes = doc.DocumentNode.Descendants().Where((_, position) => notes[scope].Contains(position)).ToArray();
            var detached = new Dictionary<HtmlNode, HtmlNode>();
            foreach (var note in orderedNotes.OrderByDescending(note => note.Ancestors().Count()))
            {
                detached[note] = note.CloneNode(true);
                note.Remove();
            }
            var noteSections = new List<(XElement Section, HtmlNode Note)>();
            foreach (var original in orderedNotes)
            {
                var note = detached[original];
                var id = $"note_{++_noteNumber}";
                var noteSection = new XElement(_ns + "section", new XAttribute("id", id), CreateTitle(_noteNumber.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                _noteTargets.Add(id);
                foreach (var anchor in HtmlAnchors(note)) RegisterAnchor(anchor, id, anchors);
                _anchorScopes.Add((noteSection, anchors));
                noteSections.Add((noteSection, note));
            }
            AppendFlow(section, doc.DocumentNode.ChildNodes, localAnchors: anchors);
            if (section.Elements().Count() == 1)
            {
                // Глава, состоявшая только из примечаний, уже представлена в notes.
                if (orderedNotes.Length == 0) section.Add(CreateXElement("empty-line"));
            }
            if (section.Elements().Count() > 1) _body.Add(section);
            foreach (var (noteSection, note) in noteSections)
            {
                AppendFlow(noteSection, note.ChildNodes, localAnchors: anchors);
                if (noteSection.Elements().Count() == 1) noteSection.Add(CreateXElement("empty-line"));
                _notesBody.Add(noteSection);
            }

            foreach (var image in chapter.Images)
            {
                _images.Add(image);
            }
        }
    }

    private static IEnumerable<string> HtmlAnchors(HtmlNode node) => node.Attributes
        .Where(attribute => attribute.Name == "id" || node.Name == "a" && attribute.Name == "name")
        .Select(attribute => CleanText(HtmlEntity.DeEntitize(attribute.Value)))
        .Where(anchor => !string.IsNullOrWhiteSpace(anchor)).Distinct(StringComparer.Ordinal);

    private void RegisterAnchor(string anchor, string id, Dictionary<string, string> localAnchors)
    {
        localAnchors.TryAdd(anchor, id);
        if (!_anchorTargets.TryAdd(anchor, id) && _anchorTargets[anchor] != id) _ambiguousAnchors.Add(anchor);
    }

    private void WithSeria(Seria seria)
    {
        if (seria != null)
        {
            var sequenceElem = CreateXElement("sequence");
            sequenceElem.SetAttributeValue("name", CleanText(seria.Name));
            if (System.Numerics.BigInteger.TryParse(seria.Number, out var number))
                sequenceElem.SetAttributeValue("number", number.ToString(System.Globalization.CultureInfo.InvariantCulture));
            _titleInfo.Add(sequenceElem);
        }
    }

    private void WithLang(string lang)
    {
        var langElem = CreateXElement("lang");
        langElem.Value = string.IsNullOrWhiteSpace(lang) ? "und" : lang;
        _titleInfo.Add(langElem);
    }

    private static string CleanText(string text)
    {
        // XElement сам экранирует &, < и >. Удаляем только недопустимые XML-символы.
        var result = new StringBuilder();
        foreach (var rune in (text ?? string.Empty).EnumerateRunes())
        {
            if (rune.Value is 0x9 or 0xA or 0xD or >= 0x20 and <= 0xD7FF
                or >= 0xE000 and <= 0xFFFD or >= 0x10000 and <= 0x10FFFF)
                result.Append(rune.ToString());
        }
        return result.ToString();
    }

    private void AppendFlow(XElement parent, IEnumerable<HtmlNode> nodes, string paragraphTag = "p",
        List<string> pendingAnchors = null, Dictionary<string, string> localAnchors = null)
    {
        XElement paragraph = null;
        var formats = new List<XElement>();
        var outputFormats = new List<XElement>();
        pendingAnchors ??= [];
        if (localAnchors == null)
        {
            localAnchors = new Dictionary<string, string>(StringComparer.Ordinal);
            _anchorScopes.Add((parent, localAnchors));
        }

        void RememberAnchors(HtmlNode node)
        {
            foreach (var attribute in node.Attributes.Where(attribute => attribute.Name == "id" || node.Name == "a" && attribute.Name == "name"))
            {
                var anchor = CleanText(HtmlEntity.DeEntitize(attribute.Value));
                if (!string.IsNullOrWhiteSpace(anchor) && !localAnchors.ContainsKey(anchor) && !pendingAnchors.Contains(anchor))
                    pendingAnchors.Add(anchor);
            }
        }

        void ApplyAnchors(XElement target)
        {
            if (pendingAnchors.Count == 0) return;
            var id = (string)target.Attribute("id") ?? $"anchor_{++_anchorNumber}";
            target.SetAttributeValue("id", id);
            foreach (var anchor in pendingAnchors)
            {
                RegisterAnchor(anchor, id, localAnchors);
            }
            pendingAnchors.Clear();
        }

        XElement InlineParent()
        {
            paragraph ??= CreateXElement(paragraphTag);
            var target = outputFormats.Count == 0 ? paragraph : outputFormats[^1];
            while (outputFormats.Count < formats.Count)
            {
                var template = formats[outputFormats.Count];
                var copy = new XElement(template.Name, template.Attributes());
                target.Add(copy);
                outputFormats.Add(copy);
                target = copy;
            }
            return target;
        }

        void Flush(bool emptyLine = false)
        {
            if (paragraph != null && (!string.IsNullOrWhiteSpace(paragraph.Value)
                || paragraph.Descendants(_ns + "image").Any()))
            {
                ApplyAnchors(paragraph);
                parent.Add(paragraph);
            }
            else if (emptyLine)
                parent.Add(CreateXElement("empty-line"));
            paragraph = null;
            outputFormats.Clear();
        }

        void Visit(HtmlNode node)
        {
            if (node.NodeType == HtmlNodeType.Comment || node.Name is "script" or "style")
                return;

            if (node.NodeType == HtmlNodeType.Text)
            {
                var text = CleanText(HtmlEntity.DeEntitize(node.InnerText));
                if (text.Length > 0)
                {
                    var target = InlineParent();
                    if (!string.IsNullOrWhiteSpace(text)) ApplyAnchors(paragraph);
                    target.Add(new XText(text));
                }
                return;
            }

            if (node.Name is "br" or "hr")
            {
                // Перенос разрывает абзац, а следующий перенос даёт пустую строку.
                // Шаблоны inline-элементов сохраняются для следующего абзаца.
                Flush(emptyLine: true);
                RememberAnchors(node);
                return;
            }

            if (node.Name == "img")
            {
                RememberAnchors(node);
                var src = node.GetAttributeValue("src", string.Empty);
                if (!string.IsNullOrWhiteSpace(src))
                {
                    var target = InlineParent();
                    ApplyAnchors(paragraph);
                    target.Add(new XElement(_ns + "image", new XAttribute(_xlink + "href", "#" + ImageId(src))));
                }
                return;
            }

            if (node.Name == "blockquote" && parent.Name.LocalName != "cite")
            {
                Flush();
                RememberAnchors(node);
                var cite = CreateXElement("cite");
                AppendFlow(cite, node.ChildNodes, pendingAnchors: pendingAnchors, localAnchors: localAnchors);
                parent.Add(cite);
                return;
            }

            if (node.Name is "h1" or "h2" or "h3" or "h4" or "h5" or "h6")
            {
                Flush();
                RememberAnchors(node);
                AppendFlow(parent, node.ChildNodes, "subtitle", pendingAnchors, localAnchors);
                return;
            }

            if (node.Name is "p" or "div" or "section" or "article" or "li" or "ul" or "ol"
                or "blockquote" or "table" or "tr" or "td" or "th")
            {
                Flush();
                RememberAnchors(node);
                foreach (var child in node.ChildNodes)
                    Visit(child);
                Flush(emptyLine: node.Name == "p" && !node.HasChildNodes);
                return;
            }

            XElement format = null;
            RememberAnchors(node);
            if (InlineTags.TryGetValue(node.Name, out var tag))
                format = CreateXElement(tag);
            else if (node.Name == "a" && !formats.Any(f => f.Name.LocalName == "a"))
            {
                var href = node.GetAttributeValue("href", string.Empty);
                if (!string.IsNullOrWhiteSpace(href))
                {
                    format = new XElement(_ns + "a",
                        new XAttribute(_xlink + "href", CleanText(HtmlEntity.DeEntitize(href))));
                    if (BookFootnotes.IsReference(node) && node.GetAttributeValue(ResolvedNoteAttribute, "") == "1")
                        format.SetAttributeValue("type", "note");
                }
            }

            // У неподдерживаемых тегов (включая u) сохраняем всё содержимое.
            if (format != null)
                formats.Add(format);
            foreach (var child in node.ChildNodes)
                Visit(child);
            if (format != null)
            {
                formats.RemoveAt(formats.Count - 1);
                if (outputFormats.Count > formats.Count)
                    outputFormats.RemoveRange(formats.Count, outputFormats.Count - formats.Count);
            }
        }

        foreach (var node in nodes)
            Visit(node);
        Flush();
        if (pendingAnchors.Count > 0)
        {
            // Конечный пустой якорь тоже нужен ссылкам; id допустим на p/subtitle, но не на span/a.
            var target = CreateXElement(paragraphTag);
            ApplyAnchors(target);
            parent.Add(target);
        }
    }

    private void ResolveAnchorLinks(XElement root, IReadOnlyDictionary<string, string> localAnchors)
    {
        foreach (var link in root.Descendants(_ns + "a"))
        {
            var href = link.Attribute(_xlink + "href");
            if (href?.Value.StartsWith('#') != true)
            {
                link.Attribute("type")?.Remove();
                continue;
            }
            var anchor = Uri.UnescapeDataString(href.Value[1..]);
            // Одинаковые HTML id в разных главах независимы. Межглавная ссылка
            // разрешается только тогда, когда во всей книге есть единственная цель.
            if (localAnchors.TryGetValue(anchor, out var target)
                || !_ambiguousAnchors.Contains(anchor) && _anchorTargets.TryGetValue(anchor, out target))
                href.Value = "#" + target;
            if (target == null || !_noteTargets.Contains(target)) link.Attribute("type")?.Remove();
        }
    }

    private XElement GetDateElement(DateTime date)
    {
        var today = date.ToString("yyyy-MM-dd");

        var dateElem = CreateXElement("date");
        dateElem.SetAttributeValue("value", today);
        dateElem.Value = today;

        return dateElem;
    }

    protected override async Task BuildInternal(Book book, string fileName)
    {
        await using var file = File.Create(fileName);

        _description.RemoveNodes();
        _titleInfo.RemoveNodes();
        _documentInfo.RemoveNodes();
        _body.RemoveNodes();
        _notesBody.RemoveNodes();
        _images.Clear();
        _anchorTargets.Clear();
        _ambiguousAnchors.Clear();
        _anchorScopes.Clear();
        _anchorNumber = 0;
        _noteTargets.Clear();
        _noteNumber = 0;

        var genres = BookGenres.Normalize(book.Genres);
        foreach (var genre in BookGenres.Fb2Codes(genres))
            _titleInfo.Add(new XElement(_ns + "genre", genre));
        AddAuthor(book.Author);
        AddCoAuthors(book.CoAuthors);
        WithTitle(book.Title);
        WithAnnotation(book.Annotation);
        // Названия источника сохраняются и при успешном переводе в код FB2.
        if (genres.Length > 0) _titleInfo.Add(new XElement(_ns + "keywords", string.Join(", ", genres)));
        WithCover(book.Cover);
        WithLang(book.Lang);
        WithSeria(book.Seria);
        WithChapters(book.Chapters);
        foreach (var scope in _anchorScopes) ResolveAnchorLinks(scope.Root, scope.Targets);
        if (!_body.Elements(_ns + "section").Any())
            _body.Add(new XElement(_ns + "section", CreateXElement("empty-line")));

        var programUsed = CreateXElement("program-used");
        programUsed.Value = "Elib2Ebook";
        _documentInfo.Add(programUsed);
        _documentInfo.Add(GetDateElement(DateTime.Today));
        WithBookUrl(book.Url);
        _documentInfo.Add(new XElement(_ns + "id", book.Url?.ToString() ?? Guid.NewGuid().ToString()));
        _documentInfo.Add(new XElement(_ns + "version", "1.0"));

        _description.Add(_titleInfo);
        _description.Add(_documentInfo);

        var xws = new XmlWriterSettings
        {
            Async = true,
            Encoding = new UTF8Encoding(false),
            Indent = true,
            NewLineHandling = NewLineHandling.Replace,
            NewLineChars = "\r\n",
        };

        await using var writer = XmlWriter.Create(file, xws);
        var cancellationToken = CancellationToken.None;

        await writer.WriteStartElementAsync(string.Empty, "FictionBook", _ns.NamespaceName);
        await writer.WriteAttributeStringAsync("xmlns", "l", null, _xlink.NamespaceName);

        await _description.WriteToAsync(writer, cancellationToken);
        await _body.WriteToAsync(writer, cancellationToken);
        if (_notesBody.HasElements) await _notesBody.WriteToAsync(writer, cancellationToken);
        foreach (var image in _images.DistinctBy(image => ImageId(image.FullName)))
        {
            await WriteBinary(writer, image);
        }

        await writer.WriteEndElementAsync();
        await writer.FlushAsync();
    }
}
