using System.Net.Http.Json;
using System.Net;
using System.Net.Http.Headers;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.DomainServices.Misc;
using Elib2Ebook.ExternalServices.Boosty.Types;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.ExternalServices.Boosty;

public class BoostyGetter(BookGetterConfig config) : GetterBase(config)
{
    public const int MaxLinkedPosts = 1250;
    protected override Uri SystemUrl => new("https://boosty.to/");

    private static Uri ApiUrl => new("https://api.boosty.to/");
    private Uri _cachedPostUri;
    private HtmlDocument _cachedPost;
    private string _accessToken;
    private static readonly Regex ChapterNumber = SequenceNumberPattern(@"глава|гл\.?|chapter|chap\.?|ch\.?");
    private static readonly Regex VolumeNumber = SequenceNumberPattern(@"том|volume|vol\.?");
    private static readonly Regex PartNumber = SequenceNumberPattern(@"часть|part|pt\.?");

    public override async Task Authorize()
    {
        _accessToken = null;
        _cachedPost = null;
        if (Config.Options.SiteSession is not { } session) return;
        if (!session.Matches("boosty-cookie", SystemUrl))
            throw new InvalidOperationException("Сохранённый сеанс предназначен для другого сайта.");
        await BoostySession.ValidateAsync(Config.Client, session.AccessToken, Config.CancellationToken);
        _accessToken = BoostySession.ReadAccessToken(session.AccessToken);
        // Host-only cookie: API и внешние изображения не получают auth-cookie сайта.
        Config.CookieContainer.Add(SystemUrl, new Cookie("auth", BoostySession.CookieValue(session.AccessToken), "/") { Secure = true });
    }

    private HttpRequestMessage CreateRequest(Uri uri)
    {
        var message = new HttpRequestMessage(HttpMethod.Get, uri);
        if (_accessToken != null && SiteMirrorRoute.SameOrigin(uri, ApiUrl))
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
            message.Headers.TryAddWithoutValidation("X-App", "web");
        }
        return message;
    }

    protected override string GetId(Uri url)
    {
        return url.GetSegment(1);
    }

    public override Task<Book> Get(Uri url) => GetBook(url, preview: false);

    public override Task<Book> GetPreview(Uri url) => GetBook(url, preview: true);

    private async Task<Book> GetBook(Uri url, bool preview)
    {
        var segments = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) throw new InvalidOperationException("Укажите страницу автора Boosty или ссылку на отдельный пост /posts/…");
        var bookId = GetId(url);
        if (segments.Length > 1)
        {
            if (segments.Length != 3 || segments[1] != "posts" || !Guid.TryParse(segments[2], out var postId))
                throw new InvalidOperationException("Укажите страницу автора Boosty или ссылку на отдельный пост /posts/…");
            return await GetSinglePost(bookId, postId, preview);
        }
        if (Config.Options.BoostyFollowPostLinks && !Config.Options.NoChapters && !preview)
            throw new InvalidOperationException("Для обхода связанных глав Boosty укажите ссылку на отдельный пост /posts/…, а не на весь блог.");
        url = SystemUrl.MakeRelativeUri($"/{bookId}");
        var doc = await GetPage(url);

        var book = new Book(url)
        {
            Cover = await GetCover(doc, url),
            Chapters = preview ? [] : await FillChapters(url, bookId),
            Title = "Exclusive content on Boosty",
            Author = GetAuthor(doc, url),
            Annotation = doc.QuerySelector("div.AboutAuthor_content_HprOc")?.InnerHtml,
        };

        return book;
    }

    private async Task<Book> GetSinglePost(string author, Guid postId, bool preview)
    {
        var url = SystemUrl.MakeRelativeUri($"/{author}/posts/{postId}");
        Config.CancellationToken.ThrowIfCancellationRequested();
        if (_cachedPostUri != url || _cachedPost == null)
        {
            _cachedPost = await GetPage(url);
            _cachedPostUri = url;
        }
        var source = _cachedPost;
        var first = ParsePost(source, url, postId, author);
        var chapters = new List<Chapter>();
        if (!Config.Options.NoChapters && !preview)
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            var posts = Config.Options.BoostyFollowPostLinks
                ? OrderLinkedPosts(await CollectLinkedPosts(first, author))
                : new List<ParsedPost> { first };
            foreach (var post in SliceToc(posts, value => value.Title))
            {
                Config.CancellationToken.ThrowIfCancellationRequested();
                Config.Logger.LogInformation("Загружаю пост {Title}", post.Title.CoverQuotes());
                chapters.Add(new Chapter { Title = post.Title, Images = await GetImages(post.Content, post.Url), Content = post.Content.DocumentNode.InnerHtml });
            }
        }
        return new Book(url)
        {
            Title = first.Title, Author = GetAuthor(source, SystemUrl.MakeRelativeUri(author)),
            // og:description у поста — автоматический отрывок его текста (иногда весь пост).
            // Как аннотация он повторно показывается читалками перед основной главой.
            // Сам текст и его законные повторения сохраняются только в Chapters.
            Cover = await GetCover(source, url), Chapters = chapters
        };
    }

    private sealed record ParsedPost(Uri Url, Guid Id, string Title, HtmlDocument Content, IReadOnlyList<Guid> Links);

    private static Regex SequenceNumberPattern(string markers)
        => new($@"(?<![\p{{L}}\p{{N}}])(?:{markers})\s*(?:№|#)?\s*(?<number>[0-9]+(?:[.,][0-9]+)?)(?![\p{{L}}\p{{N}}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static decimal? ReadSequenceNumber(Match match)
    {
        return match is { Success: true } && decimal.TryParse(match.Groups["number"].Value.Replace(',', '.'),
            NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) ? number : null;
    }

    private List<ParsedPost> OrderLinkedPosts(List<ParsedPost> posts)
    {
        var numbered = posts.Select((post, index) =>
            {
                var chapter = ChapterNumber.Match(post.Title);
                var parts = PartNumber.Matches(post.Title).Cast<Match>().ToArray();
                return new
                {
                    Post = post, Index = index, Chapter = ReadSequenceNumber(chapter),
                    Volume = ReadSequenceNumber(VolumeNumber.Match(post.Title)),
                    OuterPart = ReadSequenceNumber(parts.LastOrDefault(part => part.Index < chapter.Index)),
                    ChapterPart = ReadSequenceNumber(parts.FirstOrDefault(part => part.Index > chapter.Index))
                };
            })
            .Where(item => item.Chapter.HasValue).ToArray();
        // Ссылки в оглавлении и «предыдущая глава» часто идут в обратном порядке.
        // Сортируем числовые номера, а не названия/даты публикаций. Ненумерованные
        // оглавление, предисловие и вставки остаются на своих местах; равные ключи стабильны.
        // Неполные сведения о томах/внешних частях не превращаем в фиктивный «том 0»:
        // если хотя бы один номер не указан, на этом уровне сравниваем только главы.
        var useVolumes = numbered.Length > 0 && numbered.All(item => item.Volume.HasValue);
        var useOuterParts = numbered.Length > 0 && numbered.All(item => item.OuterPart.HasValue);
        var ordered = numbered.OrderBy(item => useVolumes ? item.Volume.Value : 0)
            .ThenBy(item => useOuterParts ? item.OuterPart.Value : 0)
            .ThenBy(item => item.Chapter).ThenBy(item => item.ChapterPart ?? 0).ToArray();
        var result = new List<ParsedPost>(posts);
        for (var i = 0; i < numbered.Length; i++) result[numbered[i].Index] = ordered[i].Post;
        Config.Logger.LogDebug("Boosty: порядок связанных постов по номерам; нумерованных {Numbered}/{Total}; учтены тома={Volumes}, внешние части={OuterParts}; перестановка={Changed}. Ненумерованные посты сохранены на своих местах",
            numbered.Length, posts.Count, useVolumes, useOuterParts,
            !posts.Select(post => post.Id).SequenceEqual(result.Select(post => post.Id)));
        return result;
    }

    private static ParsedPost ParsePost(HtmlDocument source, Uri url, Guid postId, string author)
    {
        ValidatePostAccess(source, postId);
        if (source.QuerySelector($"[data-post-id='{postId}']") == null && source.QuerySelector("[data-post-id]") != null)
            throw new InvalidOperationException("Boosty вернул другую публикацию вместо выбранного поста. Неполная книга не будет сохранена.");
        var root = FindPostRoot(source, postId);
        var title = root?.QuerySelector("[data-test-id='COMMON_POST_POSTCONTENT:TITLE']")?.GetText()
                    ?? root?.QuerySelector("h1")?.GetText();
        if (string.IsNullOrWhiteSpace(title))
            throw new InvalidOperationException("Boosty не вернул заголовок выбранного поста: возможно, изменилась разметка страницы.");
        var content = ParsePostContent(source, postId, title);
        // До обработки изображений: ссылка может быть размещена на картинке, а не на тексте.
        var links = PostArticle(source, postId).QuerySelectorAll("a[href]")
            .Select(node => LinkedPostId(url, node.GetAttributeValue("href", null), author))
            .Where(id => id.HasValue).Select(id => id.Value).Distinct().ToArray();
        return new(url, postId, title, content, links);
    }

    private static Guid? LinkedPostId(Uri source, string href, string author)
    {
        if (!Uri.TryCreate(source, HtmlEntity.DeEntitize(href)?.Trim(), out var target)
            || target.Scheme != Uri.UriSchemeHttps || !target.IsDefaultPort || target.UserInfo.Length != 0
            || !(string.Equals(target.IdnHost, "boosty.to", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(target.IdnHost, "www.boosty.to", StringComparison.OrdinalIgnoreCase))) return null;
        var segments = target.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 3 && string.Equals(segments[0], author, StringComparison.OrdinalIgnoreCase)
            && segments[1] == "posts" && Guid.TryParse(segments[2], out var id) ? id : null;
    }

    private async Task<List<ParsedPost>> CollectLinkedPosts(ParsedPost first, string author)
    {
        var posts = new List<ParsedPost> { first };
        var visited = new HashSet<Guid> { first.Id };
        var pending = new Stack<Guid>(first.Links.Reverse());
        // Итеративный обход в глубину: исходный пост, затем ссылки в порядке текста.
        // Обратные ссылки и разные query/fragment одного GUID не создают глав-дубликатов.
        while (pending.TryPop(out var id))
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(id)) continue;
            if (posts.Count >= MaxLinkedPosts)
                throw new InvalidOperationException($"Связанных постов Boosty больше {MaxLinkedPosts}. Выберите исходный пост с меньшим числом ссылок или отключите их обход. Неполная книга не будет сохранена.");
            var url = SystemUrl.MakeRelativeUri($"/{author}/posts/{id}");
            ParsedPost post;
            try
            {
                Config.Logger.LogInformation("Проверяю связанный пост Boosty {Number}: {Url}", posts.Count + 1, url);
                post = ParsePost(await GetPage(url), url, id, author);
            }
            catch (Exception error) when (error is InvalidOperationException or HttpRequestException or IOException)
            {
                throw new InvalidOperationException($"Не удалось загрузить связанный пост Boosty {url}. {error.Message} Неполная книга не будет сохранена.", error);
            }
            posts.Add(post);
            foreach (var next in post.Links.Reverse())
                if (!visited.Contains(next)) pending.Push(next);
        }
        return posts;
    }

    private static HtmlNode FindPostRoot(HtmlDocument doc, Guid postId)
        => doc.QuerySelector($"[data-post-id='{postId}']")
           ?? doc.QuerySelector("article.Post_content_ETkyT");

    private static void ValidatePostAccess(HtmlDocument doc, Guid postId)
    {
        if (string.IsNullOrWhiteSpace(doc.DocumentNode.InnerHtml))
            throw new InvalidOperationException("Boosty вернул пустую страницу поста.");
        var state = doc.QuerySelector("script#initial-state")?.InnerText;
        if (!string.IsNullOrWhiteSpace(state))
        {
            try
            {
                using var json = JsonDocument.Parse(state);
                if (Property(json.RootElement, "posts", out var posts) && Property(posts, "postsList", out var list)
                    && Property(list, "data", out var data) && Property(data, "posts", out var items)
                    && items.ValueKind == JsonValueKind.Array)
                    foreach (var item in items.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var id)
                            || id.ValueKind != JsonValueKind.String || !Guid.TryParse(id.GetString(), out var actual) || actual != postId) continue;
                        if (item.TryGetProperty("isDeleted", out var deleted) && deleted.ValueKind == JsonValueKind.True
                            || item.TryGetProperty("isBlocked", out var blocked) && blocked.ValueKind == JsonValueKind.True)
                            throw new InvalidOperationException("Выбранный пост удалён или недоступен на Boosty.");
                        if (item.TryGetProperty("hasAccess", out var access) && access.ValueKind == JsonValueKind.False)
                            throw new InvalidOperationException("Boosty не предоставил доступ к выбранному посту. Откройте его на сайте и проверьте вход и доступ аккаунта.");
                    }
            }
            catch (JsonException)
            {
                throw new InvalidOperationException("Boosty вернул повреждённые сведения о доступе к посту. Неполный пост не будет сохранён.");
            }
        }
        if (FindPostRoot(doc, postId) == null && doc.QuerySelector("form input[type=password]") != null)
            throw new InvalidOperationException("Boosty вернул страницу входа вместо выбранного поста. Войдите на сайт.");
    }

    private static bool Property(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value);
    }

    private static HtmlDocument ParsePostContent(HtmlDocument source, Guid postId, string title)
    {
        ValidatePostAccess(source, postId);
        var article = PostArticle(source, postId);
        if (article == null)
            throw new InvalidOperationException("Boosty не вернул содержимое выбранного поста: возможно, изменилась разметка страницы. Неполный пост не будет сохранён.");
        var doc = article.InnerHtml.AsHtmlDoc();
        ChapterContentCleaner.RemoveLeadingTitle(doc.DocumentNode, title);
        if (string.IsNullOrWhiteSpace(doc.DocumentNode.InnerText) && doc.QuerySelector("img[src], a[href], audio, video") == null)
            throw new InvalidOperationException("Boosty вернул пустое содержимое поста. Пустая глава не будет сохранена.");
        // Ссылки и вложения сохраняются в самом посте. Обход включается отдельной опцией.
        foreach (var img in doc.QuerySelectorAll("img"))
            if (img.ParentNode.Name == "a")
            {
                img.ParentNode.Name = "div";
                img.ParentNode.Attributes.RemoveAll();
            }
        return doc;
    }

    private static HtmlNode PostArticle(HtmlDocument source, Guid postId)
    {
        var root = FindPostRoot(source, postId);
        return root?.Name == "article" ? root
            : root?.QuerySelector("[data-test-id='COMMON_POST_POSTCONTENT:ROOT'] article")
              ?? root?.QuerySelector("article.Post_content_ETkyT");
    }

    private static Author GetAuthor(HtmlDocument doc, Uri url)
    {
        var a = doc.QuerySelector("h1");
        return new Author(a?.GetText() ?? url.GetSegment(1), url);
    }

    private async Task<IEnumerable<Chapter>> FillChapters(Uri uri, string bookId)
    {
        var result = new List<Chapter>();
        if (Config.Options.NoChapters) return result;

        foreach (var post in await GetToc(bookId))
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            Config.Logger.LogInformation($"Загружаю главу {post.Title.CoverQuotes()}");
            var chapter = new Chapter
            {
                Title = post.Title
            };

            var doc = await GetChapter(post, bookId);
            if (doc != null)
            {
                chapter.Images = await GetImages(doc, uri);
                chapter.Content = doc.DocumentNode.InnerHtml;
            }

            if (doc != null) result.Add(chapter);
        }

        return result;
    }

    private async Task<HtmlDocument> GetChapter(BoostyPost post, string bookId)
    {
        if (!post.HasAccess)
        {
            Config.Logger.LogWarning($"Пост «{post.Title}» недоступен на Boosty и не включён в книгу");
            return null;
        }

        var doc = await GetPage(SystemUrl.MakeRelativeUri($"/{bookId}/posts/{post.Id}"));
        doc = ParsePostContent(doc, post.Id, post.Title);

        foreach (var img in doc.QuerySelectorAll("img"))
        {
            if (img.ParentNode.Name == "a")
            {
                img.ParentNode.Name = "div";
                img.ParentNode.Attributes.RemoveAll();
            }
        }

        foreach (var div in doc.QuerySelectorAll("div.BlockRenderer_markup_Wtipg"))
        {
            if (string.IsNullOrWhiteSpace(div.InnerHtml))
            {
                div.InnerHtml = "<br />";
            }
        }

        return doc;
    }

    private async Task<IEnumerable<BoostyPost>> GetToc(string bookId)
    {
        var result = new List<BoostyPost>();
        var seenPosts = new HashSet<Guid>();
        var seenOffsets = new HashSet<string>(StringComparer.Ordinal);
        string offset = null;
        while (true)
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            var uri = ApiUrl.MakeRelativeUri($"/v1/blog/{bookId}/post/").AppendQueryParameter("limit", 10);
            if (offset != null) uri = uri.AppendQueryParameter("offset", offset);
            using var response = await Config.Client.SendWithTriesAsync(() => CreateRequest(uri), cancellationToken: Config.CancellationToken);
            response.EnsureDownloadSuccess();
            var content = await response.Content.ReadFromJsonAsync<BoostyApiResponse<BoostyPost[]>>(cancellationToken: Config.CancellationToken);
            if (content?.Data == null || content.Extra == null)
                throw new InvalidOperationException("Boosty не вернул список постов. Неполная книга не будет сохранена.");
            var added = 0;
            foreach (var post in content.Data)
            {
                if (post.Id == Guid.Empty) throw new InvalidOperationException("Boosty вернул пост без идентификатора");
                if (!seenPosts.Add(post.Id)) continue;
                result.Add(post);
                added++;
            }
            if (content.Extra.IsLast) break;
            offset = content.Extra.Offset;
            if (added == 0 || string.IsNullOrWhiteSpace(offset) || !seenOffsets.Add(offset))
                throw new InvalidOperationException("Boosty повторил или не вернул следующую страницу постов. Неполная книга не будет сохранена.");
        }

        result.Reverse();
        return SliceToc(result, c => c.Title);
    }

    private Task<TempFile> GetCover(HtmlDocument doc, Uri uri)
    {
        var imagePath = doc.QuerySelector("meta[property='og:image']")?.GetAttributeValue("content", null)
                        ?? doc.QuerySelector("link[rel=image_src]")?.Attributes["href"]?.Value;
        imagePath = HtmlEntity.DeEntitize(imagePath);
        return !string.IsNullOrWhiteSpace(imagePath) ? SaveImage(uri.MakeRelativeUri(imagePath)) : Task.FromResult(default(TempFile));
    }

    private async Task<HtmlDocument> GetPage(Uri uri)
    {
        using var response = await Config.Client.SendWithTriesAsync(() => CreateRequest(uri), cancellationToken: Config.CancellationToken);
        response.EnsureDownloadSuccess();
        await using var stream = await response.Content.ReadAsStreamAsync(Config.CancellationToken);
        return stream.AsHtmlDoc();
    }
}
