using System.Net;
using System.Text.RegularExpressions;
using System.Web;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.ExternalServices.Fanfics;

/// <summary>Публичный HTML-ридер Fanfics.me; выбранный браузерный сеанс передаёт общая конфигурация.</summary>
public sealed class FanficsGetter(BookGetterConfig config) : GetterBase(config)
{
    protected override Uri SystemUrl => new("https://fanfics.me/");
    private HtmlDocument _card;
    private string _cardId;
    private Uri _bookUrl;

    protected override string GetId(Uri url)
    {
        var id = url.AbsolutePath.Equals("/read.php", StringComparison.OrdinalIgnoreCase)
            ? HttpUtility.ParseQueryString(url.Query)["id"]
            : Regex.Match(url.AbsolutePath, @"^/fic([1-9]\d*)(?:/|$)").Groups[1].Value;
        if (string.IsNullOrEmpty(id) || !Regex.IsMatch(id, @"^[1-9]\d*$"))
            throw new ArgumentException("Fanfics.me: нужна ссылка на фанфик или его страницу чтения.");
        return id;
    }

    public override async Task<Book> Get(Uri url)
    {
        var id = GetId(url);
        _bookUrl = new Uri(SystemUrl, "fic" + id);
        if (Regex.IsMatch(url.AbsolutePath, @"^/fic[1-9]\d*/audio(?:/|$)", RegexOptions.IgnoreCase))
            throw new NotSupportedException($"Скачивание аудиокниг Fanfics.me пока не поддерживается. Для текстовой книги используйте {_bookUrl}.");
        Config.CancellationToken.ThrowIfCancellationRequested();
        if (_card == null || _cardId != id)
        {
            _card = await Config.Client.GetHtmlDocWithTriesAsync(_bookUrl);
            _cardId = id;
        }
        var cardHeader = _card.QuerySelector(".FicHead");
        var heading = cardHeader?.QuerySelector("h1")?.CloneNode(true);
        heading?.RemoveNodes("span");
        var title = heading?.GetText()?.Trim();
        if (string.IsNullOrWhiteSpace(title)) throw Invalid("не вернул карточку книги; возможно, требуется вход или проверка сайта");

        // У книг без обложки (например, fic42488) строки находятся прямо в FicHead.
        // Ограничиваем поиск первой карточкой, чтобы не взять автора из рекомендаций.
        var rows = cardHeader.QuerySelectorAll(".tr");
        var authorRow = rows.FirstOrDefault(row => row.QuerySelector(".title")?.GetText().Trim() == "Автор:");
        var translatorRow = rows.FirstOrDefault(row => row.QuerySelector(".title")?.GetText().Trim() == "Переводчик:");
        var authors = (authorRow ?? translatorRow)?.QuerySelectorAll(".content a.user")
            .Select(node => new Author(node.GetText().Trim(), new Uri(SystemUrl, node.GetAttributeValue("href", ""))))
            .Where(author => !string.IsNullOrWhiteSpace(author.Name)).ToArray() ?? [];
        // В переводе автор оригинала находится в отдельной таблице, не в ссылке на переводчика.
        var original = _card.QuerySelectorAll("#translation_info tr").FirstOrDefault(row =>
            row.QuerySelector("td.first")?.GetText().Trim() == "Автор:")?.QuerySelector("td.second")?.GetText().Trim();
        if (!string.IsNullOrWhiteSpace(original)) authors = [new Author(original)];
        if (authors.Length == 0) throw Invalid("не вернул автора книги");
        var book = new Book(_bookUrl)
        {
            Title = title, Author = authors[0], CoAuthors = authors.Skip(1).ToArray(),
            Annotation = _card.QuerySelector(".summary_text_fic3 [id^='summary_']")?.InnerHtml
        };
        try
        {
            var cover = _card.QuerySelector(".FicHead_cover img[src]")?.GetAttributeValue("src", null);
            if (!string.IsNullOrWhiteSpace(cover)) book.Cover = await SaveImage(new Uri(SystemUrl, cover));
            if (Config.Options.NoChapters) return book;

            var toc = ParseToc(_card, id);
            var selected = SliceToc(toc, chapter => chapter.Title).ToList();
            if (selected.Count == 0) throw Invalid("выбранный диапазон не содержит глав");
            var chapters = new List<Chapter>();
            foreach (var entry in selected)
            {
                Config.CancellationToken.ThrowIfCancellationRequested();
                Config.Logger.LogInformation("Загружаю главу {Title}", entry.Title);
                var document = await Config.Client.GetHtmlDocWithTriesAsync(entry.Url);
                var containers = document.QuerySelectorAll(".ReadContent .chapter");
                var source = containers.SingleOrDefault(node => node.Id == "c" + entry.Number);
                if (source == null) throw Invalid($"не вернул текст главы {entry.Number + 1}; возможно ограничение доступа или проверка браузера");
                var content = source.InnerHtml.AsHtmlDoc();
                content.DocumentNode.RemoveNodes("script, style, iframe, object, form, input, button, template");
                foreach (var node in content.DocumentNode.DescendantsAndSelf())
                    foreach (var attribute in node.Attributes.Where(a => a.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase)).ToArray())
                        node.Attributes.Remove(attribute);
                NormalizeNotes(content);
                var mainText = content.DocumentNode.CloneNode(true);
                mainText.RemoveNodes("[role='doc-footnote']");
                if (string.IsNullOrWhiteSpace(mainText.GetText()) && mainText.QuerySelector("img") == null)
                    throw Invalid($"вернул пустую главу {entry.Number + 1}");
                var images = await ReadImages(content, entry.Url);
                chapters.Add(new Chapter { Title = entry.Title, Content = content.DocumentNode.InnerHtml, Images = images });
            }
            book.Chapters = chapters;
            return book;
        }
        catch { book.Dispose(); throw; }
    }

    private List<Entry> ParseToc(HtmlDocument card, string id)
    {
        var entries = new List<Entry>();
        foreach (var row in card.QuerySelectorAll(".FicContentsChapterName"))
        {
            // Ссылка «слушать» вложена в .af_load перед названием. Она не является главой.
            var links = row.ChildNodes.Where(node => node.Name == "a" && node.Attributes["href"] != null).ToList();
            if (links.Count != 1) throw Invalid("не вернул однозначный адрес текстовой главы");
            var link = links[0];
            if (!Uri.TryCreate(SystemUrl, WebUtility.HtmlDecode(link.GetAttributeValue("href", "")), out var address)
                || address.Host != SystemUrl.Host || address.AbsolutePath != "/read.php")
                throw Invalid("вернул неизвестный адрес главы");
            var query = HttpUtility.ParseQueryString(address.Query);
            if (query["id"] != id || !int.TryParse(query["chapter"], out var number) || number < 0)
                throw Invalid("вернул неверный номер главы или ссылку на другую книгу");
            var title = link.GetText().Trim();
            if (title.Length == 0) throw Invalid("вернул главу без названия");
            if (entries.Any(entry => entry.Number == number)) throw Invalid("повторил главу в оглавлении");
            entries.Add(new Entry(number, title, new Uri(SystemUrl, $"read.php?id={id}&chapter={number}")));
        }
        entries = entries.OrderBy(entry => entry.Number).ToList();
        if (entries.Count == 0 || entries.Where((entry, position) => entry.Number != position).Any())
            throw Invalid("вернул пустое или неполное оглавление");
        return entries;
    }

    private static void NormalizeNotes(HtmlDocument document)
    {
        var links = document.QuerySelectorAll("a.note_link[href]");
        foreach (var group in links.GroupBy(link => WebUtility.HtmlDecode(link.GetAttributeValue("href", ""))))
        {
            if (!group.Key.StartsWith('#') || group.Key.Length < 2) throw Invalid("вернул неизвестный адрес сноски");
            var id = Uri.UnescapeDataString(group.Key[1..]);
            var targets = document.DocumentNode.Descendants().Where(node => node.Id == id).ToList();
            if (targets.Count != 1) throw Invalid("не вернул однозначный текст сноски");
            var target = targets[0];
            var referenceIds = group.Select(link => link.Id).Where(value => !string.IsNullOrWhiteSpace(value)).ToHashSet();
            if (referenceIds.Count == 0) throw Invalid("вернул сноску без обратного адреса");

            // На сайте target — пустой div, а примечание состоит из нескольких следующих p.
            // Граница — настоящий обратный переход, а не первый абзац или номер сноски.
            var nodes = new List<HtmlNode>();
            var foundBacklink = false;
            for (var node = target; node != null; node = node.NextSibling)
            {
                if (node != target && links.Any(link => link.GetAttributeValue("href", "") == "#" + node.Id)) break;
                nodes.Add(node);
                var backlinks = node.DescendantsAndSelf().Where(child => child.Name == "a"
                    && child.GetAttributeValue("class", "").Split(' ').Contains("note_link_r")
                    && referenceIds.Contains(child.GetAttributeValue("href", "").TrimStart('#'))).ToList();
                foreach (var backlink in backlinks) backlink.SetAttributeValue("role", "doc-backlink");
                if (backlinks.Count > 0) { foundBacklink = true; break; }
            }
            if (!foundBacklink) throw Invalid("вернул незавершённое примечание без обратной ссылки");
            var note = document.CreateElement("aside");
            note.Id = id;
            note.SetAttributeValue("role", "doc-footnote");
            note.SetAttributeValue("epub:type", "footnote");
            target.ParentNode.InsertBefore(note, target);
            target.Attributes.Remove("id");
            foreach (var node in nodes) { node.Remove(); note.AppendChild(node); }
            foreach (var link in group)
            {
                link.SetAttributeValue("role", "doc-noteref");
                link.SetAttributeValue("epub:type", "noteref");
            }
        }
    }

    private async Task<List<TempFile>> ReadImages(HtmlDocument content, Uri chapterUrl)
    {
        var images = new List<TempFile>();
        foreach (var node in content.QuerySelectorAll("img").ToArray())
        {
            if (Config.Options.NoImage) { node.Remove(); continue; }
            var source = WebUtility.HtmlDecode(node.GetAttributeValue("data-src", null) ?? node.GetAttributeValue("src", null));
            if (!Uri.TryCreate(chapterUrl, source, out var uri) || uri.Scheme is not ("https" or "http"))
                throw Invalid("вернул некорректный адрес иллюстрации");
            var image = await SaveIllustration(uri);
            if (image == null) { node.Remove(); continue; }
            node.Attributes.RemoveAll();
            node.SetAttributeValue("src", image.FullName);
            images.Add(image);
        }
        return images;
    }

    protected override HttpRequestMessage GetImageRequestMessage(Uri uri)
    {
        var request = base.GetImageRequestMessage(uri);
        request.Headers.Referrer = _bookUrl ?? SystemUrl;
        return request;
    }

    private static InvalidOperationException Invalid(string reason)
        => new($"Fanfics.me {reason}. Неполная книга не будет выдана за успешно скачанную.");

    private sealed record Entry(int Number, string Title, Uri Url);
}
