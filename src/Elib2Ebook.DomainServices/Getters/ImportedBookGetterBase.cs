using System.Net;
using System.Text;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Misc;
using HtmlAgilityPack;

namespace Elib2Ebook.DomainServices.Getters;

/// <summary>Выбор глав после разбора исходного файла и определения границ доступных разделов.</summary>
public abstract class ImportedBookGetterBase(BookGetterConfig config) : GetterBase(config)
{
    protected void ApplyImportedRange(Book book)
    {
        var options = Config.Options;
        options.SelectedChapterRange = null;
        if (options.NoChapters || options.Start == null && options.End == null &&
            string.IsNullOrWhiteSpace(options.StartName) && string.IsNullOrWhiteSpace(options.EndName)) return;

        try
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            var all = book.Chapters.ToArray();
            bool Outside(int? number) => number is 0 || number > all.Length || number < -all.Length;
            if (all.Length == 0 || Outside(options.Start) || Outside(options.End))
                throw new InvalidOperationException($"Запрошенная глава недоступна. В полученном файле глав: {all.Length}.");
            var selected = SliceToc(all, chapter => chapter.Title).ToArray();
            if (selected.Length == 0)
                throw new InvalidOperationException("В выбранном диапазоне нет глав. Проверьте начало и конец диапазона.");
            if (selected.Length == all.Length) return;

            book.Chapters = selected.Any(chapter => chapter.Content?.Contains("href", StringComparison.OrdinalIgnoreCase) == true)
                ? KeepLinkedNotes(all, options.SelectedChapterRange.First - 1, selected.Length)
                : selected;
        }
        catch
        {
            book.Dispose();
            throw;
        }
    }

    private Chapter[] KeepLinkedNotes(Chapter[] all, int first, int count)
    {
        // До отбора разрешаем ссылки так же, как сборщики. Обычная ссылка на соседнюю
        // главу не даёт основания переносить её текст в выбранный диапазон.
        var prepared = BookFootnotes.Prepare(all);
        var selected = prepared[first..(first + count)];
        var anchors = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>();
        var notes = new Dictionary<string, (string Html, Chapter Source)>(StringComparer.Ordinal);
        static string Fragment(HtmlNode link) => WebUtility.HtmlDecode(link.Attributes["href"]?.Value)
            is { Length: > 1 } href && href[0] == '#' ? Uri.UnescapeDataString(href[1..]) : null;

        void Include(HtmlNode root)
        {
            foreach (var node in root.DescendantsAndSelf())
            {
                if (node.Attributes["id"] is { } id) anchors.Add(WebUtility.HtmlDecode(id.Value));
                if (node.Name == "a" && node.Attributes["name"] is { } name) anchors.Add(WebUtility.HtmlDecode(name.Value));
                if (BookFootnotes.IsReference(node) && Fragment(node) is { } target) pending.Enqueue(target);
            }
        }

        // Не удерживаем деревья целых глав в памяти: для внешних сносок нужен только сам блок.
        for (var i = 0; i < prepared.Length; i++)
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            var root = EpubImportLinks.Parse(prepared[i].Content ?? "").DocumentNode;
            if (i >= first && i < first + count) Include(root);
            else
                foreach (var note in root.Descendants().Where(BookFootnotes.IsNote))
                {
                    var id = WebUtility.HtmlDecode(note.Attributes["id"]?.Value);
                    if (id != null && !notes.TryAdd(id, (note.OuterHtml, prepared[i])))
                        notes[id] = default; // Несколько целей — не угадываем, какая из них нужна.
                }
        }

        var extra = new StringBuilder();
        var images = selected[^1].Images.ToList();
        while (pending.TryDequeue(out var target))
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            if (anchors.Contains(target)) continue;
            if (!notes.Remove(target, out var note) || note.Source == null)
                throw new InvalidOperationException("Не удалось сохранить сноску для выбранных глав. Скачайте книгу без ограничения диапазона.");
            var block = EpubImportLinks.Parse(note.Html).DocumentNode.FirstChild;
            Include(block);
            if (block.Name == "li") block.Name = "div";
            extra.Append(block.OuterHtml);
            var paths = block.Descendants("img").Select(img => WebUtility.HtmlDecode(img.Attributes["src"]?.Value))
                .ToHashSet(StringComparer.Ordinal);
            if (paths.Count != 0) images.AddRange(note.Source.Images.Where(image => paths.Contains(image.FullName)));
        }
        selected[^1].Content += extra.ToString();
        selected[^1].Images = images.DistinctBy(image => image.FullName).ToList();

        // Несколько глав могут ссылаться на одну сноску. Оставляем только возвраты
        // в выбранные главы, а у обычной ссылки за пределы диапазона сохраняем подпись.
        foreach (var chapter in selected)
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            var root = EpubImportLinks.Parse(chapter.Content ?? "").DocumentNode;
            foreach (var link in root.Descendants("a").ToArray())
            {
                if (Fragment(link) is not { } id || anchors.Contains(id)) continue;
                if (link.GetAttributeValue("role", "") == "doc-backlink") link.Remove();
                else link.Attributes.Remove("href");
            }
            chapter.Content = root.InnerHtml;
        }
        return selected;
    }
}
