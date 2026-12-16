using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.ExternalServices.AuthorToday.Types;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.ExternalServices.AuthorToday;

public partial class AuthorTodayGetter(BookGetterConfig config) : GetterBase(config), IBookSeriesProvider
{
    protected override Uri SystemUrl => new("https://author.today/");

    private Uri _apiUrl => new("https://api.author.today/");

    /// <summary>
    ///  IP сайта author.today
    /// </summary>
    private Uri _systemIp => new("https://185.26.98.195/");

    /// <summary>
    /// IP сайта api.author.today
    /// </summary>
    private Uri _apiIp => new("https://185.26.98.195/");

    private bool _bypass;

    private Uri ApiUrl => _bypass ? _apiIp : _apiUrl;

    private Uri SiteUrl => _bypass ? _systemIp : SystemUrl;

    private string UserId { get; set; } = string.Empty;

    protected override string GetId(Uri url)
        => url.GetSegment(2);

    private const string AT_CERT = "rmy8LDkVZR+pSXopxUte7hFbA6I=";

    private string hashedCert => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(AT_CERT))).ToUpper();

    public override async Task Init()
    {
        Config.Client.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        Config.Client.DefaultRequestHeaders.Add("Accept-Language", "ru");
        Config.Client.DefaultRequestHeaders.Add("Accept-Encoding", "gzip, deflate, br");
        Config.Client.DefaultRequestHeaders.Add("User-Agent", "okhttp/4.12.0 X_AT_API");
        Config.Client.DefaultRequestHeaders.Add("X-AT-Client", "android_1.8.013-GMS");
        Config.Client.DefaultRequestHeaders.Add("X-AT-Certificate", hashedCert);

        // Браузерные секреты привязаны к доменам: IP-обход не должен подменять их origin.
        if (BrowserSiteSession.FromSiteAuthSession(Config.Options.SiteSession) != null)
        {
            _bypass = false;
            return;
        }

        using var response = await Config.Client.GetAsync(_apiUrl);
        _bypass = response.StatusCode != HttpStatusCode.OK;
        Config.Logger.LogInformation(
            _bypass ?
                $"Сайт {_apiUrl} не доступен. Работаю через {_apiIp}" :
                $"Сайт {_apiUrl} доступен. Работаю через него");

        Config.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "guest");
    }

    public override async Task AuthorizeBrowserSession()
    {
        _bypass = false;
        UserId = string.Empty;
        var session = BrowserSiteSession.FromSiteAuthSession(Config.Options.SiteSession)
            ?? throw new InvalidOperationException("Не найден браузерный сеанс Author.Today.");
        var authorization = session.Scopes.FirstOrDefault(scope => scope.Origin == _apiUrl.GetLeftPart(UriPartial.Authority))?
            .Headers.FirstOrDefault(header => header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)).Value;
        if (string.IsNullOrWhiteSpace(authorization))
        {
            // Тот же обмен, что AjaxUtils.getBearerToken на сайте; пароль повторно не вводится.
            using var request = new HttpRequestMessage(HttpMethod.Get, SystemUrl.MakeRelativeUri("/account/bearer-token"));
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            request.Headers.Referrer = SystemUrl;
            using var response = await Config.Client.SendAsync(request, Config.CancellationToken);
            response.EnsureDownloadSuccess();
            try
            {
                using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(Config.CancellationToken), cancellationToken: Config.CancellationToken);
                if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("token", out var token) && token.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(token.GetString()) && token.GetString() != "guest")
                    authorization = "Bearer " + token.GetString();
            }
            catch (JsonException) { /* Страница входа вместо токена не является успешной авторизацией. */ }
        }
        if (!AuthenticationHeaderValue.TryParse(authorization, out var bearer) ||
            !bearer.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(bearer.Parameter) ||
            bearer.Parameter.Any(char.IsWhiteSpace) || bearer.Parameter.Equals("guest", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Author.Today не подтвердил вход. Откройте сайт, войдите и перехватите сеанс заново.");
        Config.SetBrowserApiHeader(SystemUrl, _apiUrl, "Authorization", "Bearer " + bearer.Parameter);
        using var profile = await Config.Client.GetAsync(_apiUrl.MakeRelativeUri("/v1/account/current-user"), Config.CancellationToken);
        profile.EnsureDownloadSuccess();
        var user = await profile.Content.ReadFromJsonAsync<User>(cancellationToken: Config.CancellationToken);
        if (user is not { Id: > 0 })
            throw new InvalidOperationException("Author.Today не вернул пользователя для сохранённого сеанса. Повторите вход во вкладке «Сайты».");
        UserId = user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    public override async Task Authorize()
    {
        if (!Config.HasCredentials)
        {
            return;
        }

        var response = await Config.Client.SendAsync(
            GetDefaultMessage(
                ApiUrl.MakeRelativeUri("/v1/account/login-by-password"),
                _apiUrl,
                JsonContent.Create(
                    new
                    {
                        Config.Options.Login, Config.Options.Password
                    })));

        var data = await response.Content.ReadFromJsonAsync<AuthResponse>();

        if (!string.IsNullOrWhiteSpace(data?.Token))
        {
            Config.Logger.LogInformation("Успешно авторизовались");
            Config.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", data.Token);

            response = await Config.Client.SendWithTriesAsync(() => GetDefaultMessage(ApiUrl.MakeRelativeUri("/v1/account/current-user"), _apiUrl));
            var user = await response.Content.ReadFromJsonAsync<User>();
            UserId = user!.Id.ToString();
        }
        else
        {
            throw new Exception($"Не удалось авторизоваться. {data?.Message}");
        }
    }

    public override async Task<Book> Get(Uri url)
    {
        url = SystemUrl.MakeRelativeUri($"/work/{GetId(url)}");
        var details = await GetBookDetails(GetId(url));

        var book = new Book(url)
        {
            Cover = await GetCover(details),
            Chapters = await FillChapters(details),
            Title = details.Title,
            Author = GetAuthor(details),
            CoAuthors = GetCoAuthors(details),
            Annotation = details.Annotation,
            Seria = GetSeria(details)
        };

        await FillAdditional(book, details);

        return book;
    }

    private async Task FillAdditional(Book book, BookDetails details)
    {
        if (!Config.Options.HasAdditionalType(AdditionalTypeEnum.Images) || details.GalleryImages == null || details.GalleryImages.Length == 0)
        {
            return;
        }

        Config.Logger.LogInformation("Загружаю дополнительные иллюстрации");
        foreach (var image in details.GalleryImages)
        {
            book.AdditionalFiles.Add(AdditionalTypeEnum.Images, await SaveIllustration(SystemUrl.MakeRelativeUri(image.Url)));
        }

        Config.Logger.LogInformation("Дополнительные иллюстрации загружены");
    }

    private HttpRequestMessage GetDefaultMessage(Uri uri, Uri host, HttpContent content = null)
    {
        var message = new HttpRequestMessage(content == null ? HttpMethod.Get : HttpMethod.Post, uri);
        message.Content = content;
        message.Version = Config.Client.DefaultRequestVersion;

        foreach (var header in Config.Client.DefaultRequestHeaders)
        {
            message.Headers.Add(header.Key, header.Value);
        }

        message.Headers.Host = host.Host;

        return message;
    }

    private async Task<BookDetails> GetBookDetails(string bookId)
    {
        var response = await Config.Client.SendWithTriesAsync(() => GetDefaultMessage(ApiUrl.MakeRelativeUri($"/v1/work/{bookId}/details"), _apiUrl));
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new Exception("Книга не найдена");
        }

        return await response.Content.ReadFromJsonAsync<BookDetails>();
    }

    private Author GetAuthor(BookDetails book)
    {
        return new Author(book.AuthorFio, SystemUrl.MakeRelativeUri($"/u/{book.AuthorUserName}/works"));
    }

    private IEnumerable<Author> GetCoAuthors(BookDetails book)
    {
        var result = new List<Author>();
        if (!string.IsNullOrWhiteSpace(book.CoAuthorFio))
        {
            result.Add(new Author(book.CoAuthorFio, SystemUrl.MakeRelativeUri($"/u/{book.CoAuthorUserName}/works")));
        }

        return result;
    }

    private Seria GetSeria(BookDetails book)
    {
        if (!book.SeriesId.HasValue)
        {
            return null;
        }

        return new Seria
        {
            Name = book.SeriesTitle.Trim(),
            Number = book.SeriesWorkNumber.HasValue ? book.SeriesWorkNumber.ToString() : string.Empty,
            Url = SystemUrl.MakeRelativeUri($"/work/series/{book.SeriesId}")
        };
    }

    private Task<TempFile> GetCover(BookDetails book)
    {
        return !string.IsNullOrWhiteSpace(book.CoverUrl) ? SaveImage(book.CoverUrl.AsUri()) : Task.FromResult(default(TempFile));
    }

    protected override HttpRequestMessage GetImageRequestMessage(Uri uri)
    {
        if (uri.IsSameHost(SystemUrl) || uri.IsSameSubDomain(SystemUrl))
        {
            // CDN задаёт размер/формат картинки в query; без него скачивается оригинал.
            return GetDefaultMessage(SiteUrl.MakeRelativeUri(uri.PathAndQuery), uri);
        }

        return base.GetImageRequestMessage(uri);
    }

    private async Task<IEnumerable<Chapter>> FillChapters(BookDetails book)
    {
        var result = new List<Chapter>();
        if (Config.Options.NoChapters)
        {
            return result;
        }

        foreach (var atChapter in await GetChapters(book))
        {
            var title = atChapter.Title.ReplaceNewLine();
            Config.Logger.LogInformation($"Загружаю главу {title.CoverQuotes()}");

            var chapter = new Chapter
            {
                Title = title
            };

            if (atChapter.IsSuccessful)
            {
                var chapterDoc = atChapter.Decode(UserId, AT_CERT).AsHtmlDoc();
                chapter.Images = await GetImages(chapterDoc, SystemUrl);
                chapter.Content = chapterDoc.DocumentNode.InnerHtml;
            }
            else
            {
                Config.Logger.LogWarning($"Глава «{title}» недоступна на Author.Today (код {atChapter.Code ?? "не указан"}) и не включена в текст книги");
            }

            result.Add(chapter);
        }

        return result;
    }

    private async Task<IEnumerable<AuthorTodayChapter>> GetChapters(BookDetails book)
    {
        var result = new List<AuthorTodayChapter>();

        var selected = SliceToc(book.Chapters.Where(c => !c.IsDraft).OrderBy(c => c.SortOrder).DistinctBy(c => c.Id).ToList(), c => c.Title).ToList();
        foreach (var chunk in selected.Chunk(100))
        {
            var ids = string.Join("&", chunk.Select((c, i) => $"ids[{i}]={c.Id}"));
            var uri = ApiUrl.MakeRelativeUri($"/v1/work/{book.Id}/chapter/many-texts?{ids}");
            using var response = await Config.Client.SendWithTriesAsync(() => GetDefaultMessage(uri, _apiUrl));
            response.EnsureDownloadSuccess();
            var chapters = await response.Content.ReadFromJsonAsync<AuthorTodayChapter[]>();
            var byId = (chapters ?? []).DistinctBy(c => c.Id).ToDictionary(c => c.Id);
            var missing = chunk.Count(c => !byId.ContainsKey(c.Id));
            if (missing > 0)
            {
                throw new InvalidOperationException($"Author.Today не вернул {missing} из {chunk.Length} запрошенных глав. Неполная книга не будет сохранена.");
            }

            result.AddRange(chunk.Select(c => byId[c.Id]));
        }

        return result;
    }
}
