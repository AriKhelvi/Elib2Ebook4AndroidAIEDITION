using System.Net;
using Elib2Ebook.DomainServices.Extensions;
using HtmlAgilityPack;

namespace Elib2Ebook.ExternalServices.Litres;

/// <summary>Сопоставляет ссылки note в тексте FB3 с блоками notebody из общего раздела notes.</summary>
internal sealed class Fb3Notes
{
    private readonly Dictionary<string, HtmlNode> _bodies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _targets = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reserved = new(StringComparer.Ordinal);
    private int _next;
    public int Attached => _targets.Count;
    public int Missing { get; private set; }

    public Fb3Notes(HtmlDocument document)
    {
        foreach (var node in document.DocumentNode.Descendants())
        {
            var id = WebUtility.HtmlDecode(node.Attributes["id"]?.Value);
            if (string.IsNullOrWhiteSpace(id)) continue;
            _reserved.Add(id);
            if (node.Name != "notebody" || !node.Ancestors("notes").Any()) continue;
            if (!_bodies.TryAdd(id, node)) _bodies[id] = null;
        }
    }

    // Общее примечание помещаем только в первую главу со ссылкой. При выборе диапазона
    // ImportedBookGetterBase перенесёт его к нужной главе, а сборщики добавят обратные ссылки.
    public IEnumerable<HtmlNode> Attach(HtmlNode section, HtmlNode[] titleNotes)
    {
        var doc = section.OwnerDocument;
        if (titleNotes.Length > 0)
        {
            var line = doc.CreateElement("p");
            line.AppendChild(doc.CreateTextNode("К заголовку"));
            foreach (var reference in titleNotes)
            {
                line.AppendChild(doc.CreateTextNode(" "));
                line.AppendChild(reference);
            }
            section.PrependChild(line);
        }

        foreach (var reference in section.Descendants("note").ToArray())
        {
            var href = WebUtility.HtmlDecode(reference.GetAttributeValue("href", "")).Trim();
            var id = href.StartsWith('#') ? href[1..] : href;
            var label = reference.GetText().Trim();
            var text = doc.CreateTextNode(WebUtility.HtmlEncode(label.Length == 0 ? "[*]" : label));
            if (!_bodies.TryGetValue(id, out var source) || source == null ||
                source.Descendants("clipped").Any() || !source.ChildNodes.Any(node => node.Name != "title" &&
                    (!string.IsNullOrWhiteSpace(node.GetText()) || node.Name == "img" || node.Descendants("img").Any())))
            {
                Missing++;
                reference.ParentNode.ReplaceChild(text, reference);
                continue;
            }

            if (!_targets.TryGetValue(id, out var target))
            {
                do { target = $"e2e-fb3-note-{++_next}"; } while (!_reserved.Add(target));
                _targets.Add(id, target);
                var body = source.CloneNode(true);
                body.Name = "div";
                body.SetAttributeValue("id", target);
                body.SetAttributeValue("role", "doc-footnote");
                foreach (var title in body.Descendants("title").ToArray()) title.Name = "div";
                section.AppendChild(body);
                yield return body;
            }
            var link = doc.CreateElement("a");
            link.SetAttributeValue("href", "#" + target);
            link.SetAttributeValue("role", "doc-noteref");
            link.AppendChild(text);
            reference.ParentNode.ReplaceChild(link, reference);
        }
    }
}
