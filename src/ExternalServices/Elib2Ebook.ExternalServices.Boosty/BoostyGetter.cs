using System.Net.Http.Json;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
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
    protected override Uri SystemUrl => new("https://boosty.to/");

    private static Uri ApiUrl => new("https://api.boosty.to/");
    private Uri _cachedPostUri;
    private HtmlDocument _cachedPost;
    private string _accessToken;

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

    public override async Task<Book> Get(Uri url)
    {
        var segments = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) throw new InvalidOperationException("Укажите страницу автора Boosty или ссылку на отдельный пост /posts/…");
        var bookId = GetId(url);
        if (segments.Length > 1)
        {
            if (segments.Length != 3 || segments[1] != "posts" || !Guid.TryParse(segments[2], out var postId))
                throw new InvalidOperationException("Укажите страницу автора Boosty или ссылку на отдельный пост /posts/…");
            return await GetSinglePost(bookId, postId);
        }
        url = SystemUrl.MakeRelativeUri($"/{bookId}");
        var doc = await GetPage(url);

        var book = new Book(url)
        {
            Cover = await GetCover(doc, url),
            Chapters = await FillChapters(url, bookId),
            Title = "Exclusive content on Boosty",
            Author = GetAuthor(doc, url),
            Annotation = doc.QuerySelector("div.AboutAuthor_content_HprOc")?.InnerHtml,
        };

        return book;
    }

    private async Task<Book> GetSinglePost(string author, Guid postId)
    {
        var url = SystemUrl.MakeRelativeUri($"/{author}/posts/{postId}");
        Config.CancellationToken.ThrowIfCancellationRequested();
        if (_cachedPostUri != url || _cachedPost == null)
        {
            _cachedPost = await GetPage(url);
            _cachedPostUri = url;
        }
        var source = _cachedPost;
        ValidatePostAccess(source, postId);
        var root = FindPostRoot(source, postId);
        var title = root?.QuerySelector("[data-test-id='COMMON_POST_POSTCONTENT:TITLE']")?.GetText()
                    ?? root?.QuerySelector("h1")?.GetText();
        if (string.IsNullOrWhiteSpace(title))
            throw new InvalidOperationException("Boosty не вернул заголовок выбранного поста: возможно, изменилась разметка страницы.");
        var content = ParsePostContent(source, postId, title);
        var chapters = new List<Chapter>();
        if (!Config.Options.NoChapters)
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            foreach (var _ in SliceToc(new[] { title }, value => value))
            {
                Config.Logger.LogInformation("Загружаю пост {Title}", title.CoverQuotes());
                chapters.Add(new Chapter { Title = title, Images = await GetImages(content, url), Content = content.DocumentNode.InnerHtml });
            }
        }
        return new Book(url)
        {
            Title = title, Author = GetAuthor(source, SystemUrl.MakeRelativeUri(author)),
            Annotation = source.QuerySelector("meta[property='og:description']")?.GetAttributeValue("content", null),
            Cover = await GetCover(source, url), Chapters = chapters
        };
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
        var root = FindPostRoot(source, postId);
        var article = root?.Name == "article" ? root
            : root?.QuerySelector("[data-test-id='COMMON_POST_POSTCONTENT:ROOT'] article")
              ?? root?.QuerySelector("article.Post_content_ETkyT");
        if (article == null)
            throw new InvalidOperationException("Boosty не вернул содержимое выбранного поста: возможно, изменилась разметка страницы. Неполный пост не будет сохранён.");
        var doc = article.InnerHtml.AsHtmlDoc();
        ChapterContentCleaner.RemoveLeadingTitle(doc.DocumentNode, title);
        if (string.IsNullOrWhiteSpace(doc.DocumentNode.InnerText) && doc.QuerySelector("img[src], a[href], audio, video") == null)
            throw new InvalidOperationException("Boosty вернул пустое содержимое поста. Пустая глава не будет сохранена.");
        // Ссылки и вложения сохраняются в самом посте. Обход связанных публикаций не запускается.
        foreach (var img in doc.QuerySelectorAll("img"))
            if (img.ParentNode.Name == "a")
            {
                img.ParentNode.Name = "div";
                img.ParentNode.Attributes.RemoveAll();
            }
        return doc;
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
