using System.Net;
using Elib2Ebook.Domain.Book;
using HtmlAgilityPack;

namespace Elib2Ebook.DomainServices.Misc;

/// <summary>Семантика сносок и обратные ссылки без угадывания по номеру или тексту ссылки.</summary>
public static class BookFootnotes
{
    private readonly record struct Key(int Chapter, int Node);
    private sealed record NodeInfo(Key Key, string Id, string Name);
    private sealed record Anchor(Key Node, NodeInfo Block, Key[] Ancestors, bool IsExplicitNote, bool IsEndnote);
    private sealed record Reference(NodeInfo Node, string Fragment, bool Explicit, HashSet<Key> Ancestors);
    private sealed record NotePlan(NodeInfo Node, string Id, bool Endnote);
    private sealed record ReferencePlan(NodeInfo Node, string Id, NotePlan Note, int Number);

    public static bool IsReference(HtmlNode node) => node?.Name == "a" && !IsBacklink(node)
        && (HasToken(node, "epub:type", "noteref") || HasToken(node, "role", "doc-noteref")
            || HasToken(node, "rel", "note") || HasToken(node, "class", "footnote"));

    public static bool IsNote(HtmlNode node) => node != null &&
        (HasToken(node, "epub:type", "footnote") || HasToken(node, "epub:type", "endnote")
            || HasToken(node, "role", "doc-footnote") || HasToken(node, "role", "doc-endnote")
            || HasToken(node, "class", "footnote-content"));

    public static Chapter[] Prepare(IEnumerable<Chapter> chapters)
    {
        ArgumentNullException.ThrowIfNull(chapters);
        var result = chapters.Select(chapter => new Chapter
        {
            Title = chapter.Title, Content = chapter.Content, Images = chapter.Images
        }).ToArray();
        var anchors = new Dictionary<string, List<Anchor>>(StringComparer.Ordinal);
        var owners = new Dictionary<string, HashSet<Key>>(StringComparer.Ordinal);
        var references = new List<Reference>();

        // В памяти остаётся только индекс. DOM других глав не удерживаем.
        for (var chapter = 0; chapter < result.Length; chapter++)
        {
            var document = Parse(result[chapter].Content);
            var nodes = document.DocumentNode.DescendantsAndSelf().ToArray();
            var positions = nodes.Select((node, index) => (node, index)).ToDictionary(item => item.node, item => item.index);
            NodeInfo Info(HtmlNode node) => node == null ? null : new(new Key(chapter, positions[node]),
                Attribute(node, "id"), node.Name == "a" ? Attribute(node, "name") : null);
            foreach (var node in nodes)
            {
                var info = Info(node);
                foreach (var id in new[] { info.Id, info.Name }.Where(ValidAnchor).Distinct(StringComparer.Ordinal))
                {
                    if (!owners.TryGetValue(id, out var keys)) owners[id] = keys = [];
                    keys.Add(info.Key);
                    var explicitNote = AncestorsAndSelf(node).FirstOrDefault(parent => IsNote(parent) && IsBlock(parent));
                    // Один голый a/span-якорь не разрешает переносить его родительский div:
                    // такой div может содержать всю главу, а не отдельное примечание.
                    var block = explicitNote ?? (IsBlock(node) ? node : null);
                    if (!anchors.TryGetValue(id, out var entries)) anchors[id] = entries = [];
                    entries.Add(new(info.Key, Info(block), AncestorsAndSelf(node).Select(parent => new Key(chapter, positions[parent])).ToArray(), explicitNote != null,
                        HasToken(explicitNote, "epub:type", "endnote") || HasToken(explicitNote, "role", "doc-endnote")));
                }
                if (node.Name != "a" || IsBacklink(node)) continue;
                var fragment = Fragment(node);
                if (fragment == null) continue;
                references.Add(new(info, fragment, IsReference(node),
                    AncestorsAndSelf(node).Skip(1).Select(parent => new Key(chapter, positions[parent])).ToHashSet()));
            }
        }

        var reserved = owners.Keys.ToHashSet(StringComparer.Ordinal);
        string Identifier(NodeInfo node, string kind)
        {
            foreach (var value in new[] { node.Id, node.Name }.Where(ValidAnchor))
                if (owners.TryGetValue(value, out var keys) && keys.Count == 1) return value;
            var basis = $"e2e-{kind}-{node.Key.Chapter + 1}-{node.Key.Node}";
            var candidate = basis;
            for (var number = 2; !reserved.Add(candidate); number++) candidate = basis + "-" + number;
            return candidate;
        }

        var notes = new Dictionary<Key, NotePlan>();
        var resolved = new List<ReferencePlan>();
        var candidates = new List<(Reference Reference, Anchor Target)>();
        foreach (var reference in references)
        {
            if (!anchors.TryGetValue(reference.Fragment, out var matches)) continue;
            var local = matches.Where(match => match.Node.Chapter == reference.Node.Key.Chapter).ToArray();
            var eligible = local.Length > 0 ? local : matches.ToArray();
            if (eligible.Length != 1) continue;
            var target = eligible[0];
            candidates.Add((reference, target));
            if (target.Block == null || reference.Ancestors.Contains(target.Block.Key)
                || !reference.Explicit && !target.IsExplicitNote) continue;
            if (!notes.TryGetValue(target.Block.Key, out var note))
            {
                note = new(target.Block, Identifier(target.Block, "note"), target.IsEndnote);
                notes.Add(target.Block.Key, note);
            }
        }
        // Все ссылки на уже подтверждённую цель нормализуются сразу, независимо от порядка.
        // Иначе следующий Prepare мог бы принять новую семантику блока за ещё одну сноску.
        foreach (var (reference, target) in candidates)
        {
            var note = target.Ancestors.Select(key => notes.GetValueOrDefault(key)).FirstOrDefault(value => value != null);
            if (note != null && !reference.Ancestors.Contains(note.Node.Key))
                resolved.Add(new(reference.Node, Identifier(reference.Node, "noteref"), note, resolved.Count + 1));
        }

        var chapterNotes = notes.Values.ToLookup(note => note.Node.Key.Chapter);
        var chapterReferences = resolved.ToLookup(reference => reference.Node.Key.Chapter);
        var noteReferences = resolved.ToLookup(reference => reference.Note.Node.Key);
        for (var chapter = 0; chapter < result.Length; chapter++)
        {
            if (!chapterNotes.Contains(chapter) && !chapterReferences.Contains(chapter)) continue;
            var document = Parse(result[chapter].Content);
            var nodes = document.DocumentNode.DescendantsAndSelf().ToArray();
            foreach (var note in chapterNotes[chapter])
            {
                var node = nodes[note.Node.Key.Node];
                AssignId(node, note.Id, true);
                SetSemantics(node, "epub:type", note.Endnote ? "endnote" : "footnote", "footnote", "endnote");
                // doc-footnote на li отменяет семантику элемента списка для accessibility.
                if (node.Name != "li") SetSemantics(node, "role", "doc-footnote", "doc-footnote", "doc-endnote");
                else
                {
                    var roles = Tokens(Attribute(node, "role")).Where(role =>
                        !role.Equals("doc-footnote", StringComparison.OrdinalIgnoreCase)
                        && !role.Equals("doc-endnote", StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (roles.Length == 0) node.Attributes.Remove("role");
                    else node.SetAttributeValue("role", string.Join(" ", roles));
                }
            }
            foreach (var reference in chapterReferences[chapter])
            {
                var node = nodes[reference.Node.Key.Node];
                AssignId(node, reference.Id, false);
                node.SetAttributeValue("href", "#" + Uri.EscapeDataString(reference.Note.Id));
                SetSemantics(node, "epub:type", "noteref", "noteref");
                SetSemantics(node, "role", "doc-noteref", "doc-noteref");
            }
            foreach (var note in chapterNotes[chapter])
            {
                var node = nodes[note.Node.Key.Node];
                foreach (var reference in noteReferences[note.Node.Key])
                {
                    // Существующая обратная ссылка сохраняется; повторный Prepare не добавляет дубль.
                    var backlink = node.Descendants("a").FirstOrDefault(link => Fragment(link) == reference.Id);
                    if (backlink == null)
                    {
                        var target = node.Name == "p" ? node : node.ChildNodes.FirstOrDefault(child =>
                            child.Name == "p" && HasToken(child, "class", "e2e-footnote-backlinks"));
                        if (target == null)
                        {
                            target = document.CreateElement("p");
                            target.SetAttributeValue("class", "e2e-footnote-backlinks");
                            node.AppendChild(target);
                        }
                        if (target.HasChildNodes) target.AppendChild(document.CreateTextNode(" "));
                        backlink = document.CreateElement("a");
                        backlink.SetAttributeValue("href", "#" + Uri.EscapeDataString(reference.Id));
                        backlink.AppendChild(document.CreateTextNode($"Назад к ссылке {reference.Number}"));
                        target.AppendChild(backlink);
                    }
                    SetSemantics(backlink, "role", "doc-backlink", "doc-backlink", "doc-noteref");
                }
            }
            result[chapter].Content = document.DocumentNode.InnerHtml;
        }
        return result;
    }

    private static bool IsBacklink(HtmlNode node) => HasToken(node, "role", "doc-backlink");
    private static bool IsBlock(HtmlNode node) => node.Name is "div" or "p" or "li" or "aside" or "section";
    private static bool ValidAnchor(string value) => !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
    private static string Attribute(HtmlNode node, string name) => WebUtility.HtmlDecode(node?.Attributes[name]?.Value);
    private static bool HasToken(HtmlNode node, string attribute, string token)
        => Tokens(Attribute(node, attribute)).Contains(token, StringComparer.OrdinalIgnoreCase);
    private static IEnumerable<string> Tokens(string value) => (value ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
    private static void SetSemantics(HtmlNode node, string attribute, string primary, params string[] replace)
        => node.SetAttributeValue(attribute, string.Join(" ", new[] { primary }.Concat(Tokens(Attribute(node, attribute))
            .Where(value => !replace.Contains(value, StringComparer.OrdinalIgnoreCase))).Distinct(StringComparer.OrdinalIgnoreCase)));
    private static string Fragment(HtmlNode node)
    {
        var href = Attribute(node, "href");
        if (href?.StartsWith('#') != true || href.Length == 1) return null;
        var id = Uri.UnescapeDataString(href[1..]);
        return ValidAnchor(id) ? id : null;
    }
    private static IEnumerable<HtmlNode> AncestorsAndSelf(HtmlNode node)
    {
        for (; node != null; node = node.ParentNode) yield return node;
    }
    private static HtmlDocument Parse(string content)
    {
        var document = new HtmlDocument();
        document.LoadHtml(content ?? "");
        return document;
    }
    private static void AssignId(HtmlNode node, string id, bool isNote)
    {
        var old = Attribute(node, "id");
        if (ValidAnchor(old) && old != id)
        {
            var alias = node.OwnerDocument.CreateElement("span");
            alias.SetAttributeValue("id", old);
            if (isNote) node.PrependChild(alias);
            else node.ParentNode.InsertBefore(alias, node);
            if (Attribute(node, "name") == old) node.Attributes.Remove("name");
        }
        node.SetAttributeValue("id", id);
    }
}
