using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.ExternalServices.MyBook.Types;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;
using Microsoft.Extensions.Logging;
using OAuth;

namespace Elib2Ebook.ExternalServices.MyBook;

public class MyBookGetter(BookGetterConfig config) : ImportedBookGetterBase(config)
{
    protected override Uri SystemUrl => new("https://mybook.ru/");

    private const string CONSUMER_KEY = "830968793b2a44c688400319f4a77231";
    private const string CONSUMER_SECRET = "HhaxXsMryrLz49R4";
    private const string IDENTIFIER = "47b17a4c8231a28f06c6c836d0b5f6f2134cb74d";

    private HttpClient _apiClient;
    private bool _browserSession;

    private MyBookAuth _token = new()
    {
        Secret = "fYFPndYhOTW6YxIJ", Token = "f8d32ef906664ed3a1525b7298aac461"
    };

    private Uri GetMainUrl(Uri uri)
    {
        return SystemUrl.MakeRelativeUri($"{uri.GetSegment(1)}/{uri.GetSegment(2)}/{uri.GetSegment(3)}");
    }

    public override Task Init()
    {
        _apiClient = Config.CreateAdditionalClient();
        _apiClient.Timeout = Config.Client.Timeout;
        _apiClient.DefaultRequestHeaders.Add("User-Agent", "MyBook/6.6.0 (iPhone; iOS 16.0.3; Scale/3.00)");
        _apiClient.DefaultRequestHeaders.Add("Accept", "application/json; version=4");
        return Task.CompletedTask;
    }

    private void SetAuthHeader(string method, Uri uri)
    {
        if (_browserSession) return;
        var client = new OAuthRequest
        {
            Method = method,
            SignatureMethod = OAuthSignatureMethod.HmacSha1,
            ConsumerKey = CONSUMER_KEY,
            ConsumerSecret = CONSUMER_SECRET,
            RequestUrl = uri.ToString(),
            Version = "1.0",
            Token = _token.Token,
            TokenSecret = _token.Secret
        };

        _apiClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("OAuth", client.GetAuthorizationHeader().Replace("OAuth", string.Empty).Trim());
    }

    public override async Task Authorize()
    {
        if (!Config.HasCredentials)
        {
            return;
        }

        var authUrl = SystemUrl.MakeRelativeUri("/api/auth/");
        SetAuthHeader("POST", authUrl);

        var payload = new
        {
            identifier = IDENTIFIER, email = Config.Options.Login, password = Config.Options.Password
        };

        using var response = await _apiClient.PostAsJsonAsync(authUrl, payload);
        if (response.StatusCode == HttpStatusCode.OK)
        {
            Config.Logger.LogInformation("Успешно авторизовались");
        }
        else
        {
            var message = await response.Content.ReadAsStringAsync();
            throw new Exception($"Не удалось авторизоваться. {message}");
        }

        _token = await response.Content.ReadFromJsonAsync<MyBookAuth>();
    }

    public override Task AuthorizeBrowserSession()
    {
        var snapshot = BrowserSiteSession.FromSiteAuthSession(Config.Options.SiteSession)
            ?? throw new InvalidOperationException("Выберите браузерный сеанс MyBook.");
        _browserSession = true;
        _apiClient?.DefaultRequestHeaders.Remove("Authorization");
        // OAuth 1 подписывает конкретные метод/URL/nonce. Заголовок из одной XHR не является
        // переносимым токеном: читалка сайта использует собственные cookie и выданный EPUB-prefix.
        foreach (var scope in snapshot.Scopes)
            if (scope.Headers.TryGetValue("Authorization", out var value) && value.StartsWith("OAuth ", StringComparison.OrdinalIgnoreCase))
                Config.SetBrowserHeader(new Uri(scope.Origin), "Authorization", null);
        return Task.CompletedTask;
    }

    private static T GetNextData<T>(HtmlDocument doc, string node)
    {
        var json = doc.QuerySelector("#__NEXT_DATA__").InnerText;
        return JsonDocument.Parse(json)
            .RootElement.GetProperty("props")
            .GetProperty("initialProps")
            .GetProperty("pageProps")
            .GetProperty(node)
            .GetRawText()
            .Deserialize<T>();
    }

    private async Task<MyBookBook> GetDetails(Uri url)
    {
        var doc = await Config.Client.GetHtmlDocWithTriesAsync(url);
        var details = GetNextData<MyBookBook>(doc, "book");

        if (details.Type == "audio")
        {
            var bookId = details.Connected?.Id ?? details.MapFiles.FirstOrDefault(b => b.Book != 0)?.Book;
            if (bookId.HasValue)
            {
                return await GetDetailsApi(bookId.Value);
            }
        }

        return details;
    }

    private async Task<MyBookBook> GetDetailsApi(long bookId)
    {
        var apiUrl = SystemUrl.MakeRelativeUri($"/api/v1/books/{bookId}/");
        SetAuthHeader("GET", apiUrl);
        return await _apiClient.GetFromJsonAsync<MyBookBook>(apiUrl);
    }

    public override async Task<Book> Get(Uri url)
    {
        url = GetMainUrl(url);
        var details = await GetDetails(url);

        var book = new Book(url)
        {
            Cover = await GetCover(details), Title = details.Name, Author = GetAuthor(details), Annotation = details.Annotation,
        };

        if (_browserSession && details.Type != "audio")
        {
            if (!Config.Options.NoChapters)
            {
                var reader = await MyBookWebReader.DownloadAsync(Config.Client,
                    new Uri(url.AbsoluteUri.TrimEnd('/') + "/reader/"), details.Id, Config.TempFolder.Path,
                    !Config.Options.NoImage, Config.CancellationToken);
                using (reader.File)
                    book.Chapters = await FillChaptersFromEpub(reader.File, splitNumberedHeadings: true);
                if (reader.IsPreview)
                    Config.Logger.LogWarning("MyBook предоставил только ознакомительный фрагмент. Для полной книги проверьте доступ выбранного аккаунта на сайте.");
            }
        }
        else if (details.Type != "audio")
        {
            var bookUrl = SystemUrl.MakeRelativeUri(details.BookFile);
            SetAuthHeader("GET", bookUrl);
            using var response = await _apiClient.GetAsync(bookUrl);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new Exception("Не удалось получить книгу");
            }

            var origBook = await TempFile.Create(bookUrl, Config.TempFolder.Path, bookUrl.GetFileName(), await response.Content.ReadAsStreamAsync());

            if (Config.Options.HasAdditionalType(AdditionalTypeEnum.Books))
            {
                book.AdditionalFiles.Add(AdditionalTypeEnum.Books, origBook);
            }

            book.Chapters = await FillChaptersFromEpub(origBook, splitNumberedHeadings: true);
        }

        if (details.Type != "audio") ApplyImportedRange(book);

        if (Config.Options.HasAdditionalType(AdditionalTypeEnum.Audio))
        {
            if (details.Type == "audio")
            {
                book.AdditionalFiles.Add(AdditionalTypeEnum.Audio, await GetAudio(details.Id));
            }

            if (details.Connected is { Type: "audio" })
            {
                book.AdditionalFiles.Add(AdditionalTypeEnum.Audio, await GetAudio(details.Connected.Id));
            }
        }

        return book;
    }

    private async Task<List<TempFile>> GetAudio(long bookId)
    {
        var result = new List<TempFile>();
        var details = await GetDetailsApi(bookId);
        var files = details.Files.Where(node => node is JsonObject).Select(node => node.Deserialize<MyBookFile>()).ToList();

        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            var url = SystemUrl.MakeRelativeUri(file.Url);

            Config.Logger.LogInformation($"Загружаю аудиофайл {i + 1}/{files.Count} {url}");
            SetAuthHeader("GET", url);

            var name = file.Title;
            var ext = Path.GetExtension(url.GetFileName());

            using var response = await _apiClient.GetAsync(url);
            result.Add(await TempFile.Create(url, Config.TempFolder.Path, $"{file.Order}_{name}{ext}", await response.Content.ReadAsStreamAsync()));
            Config.Logger.LogInformation($"Аудиофайл файл {i + 1}/{files.Count} {url} загружен");
        }

        return result;
    }

    private Task<TempFile> GetCover(MyBookBook book)
    {
        return !string.IsNullOrWhiteSpace(book.Cover) ? SaveImage($"https://i3.mybook.io/p/x378/{book.Cover.TrimStart('/')}".AsUri()) : Task.FromResult(default(TempFile));
    }

    private Author GetAuthor(MyBookBook book)
    {
        if (book.Authors.Length == 0)
        {
            return new Author("MyBook");
        }

        var author = book.Authors[0];
        return string.IsNullOrWhiteSpace(author.Url) ? new Author(author.Name) : new Author(author.Name, SystemUrl.MakeRelativeUri(author.Url));
    }

    public override void Dispose()
    {
        base.Dispose();
        _apiClient?.Dispose();
    }
}
