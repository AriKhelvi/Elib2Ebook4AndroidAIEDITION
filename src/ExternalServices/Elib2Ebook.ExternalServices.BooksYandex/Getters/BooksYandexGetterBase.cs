using System.Net;
using System.Net.Http.Json;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.DomainServices.Misc;
using Elib2Ebook.ExternalServices.BooksYandex.Types;

namespace Elib2Ebook.ExternalServices.BooksYandex.Getters;

public abstract class BooksYandexGetterBase(BookGetterConfig config) : GetterBase(config)
{
    protected override Uri SystemUrl => new("https://books.yandex.ru/");

    protected abstract string[] Paths { get; }
    private string _browserCookies;
    private string _apiToken;

    protected override string GetId(Uri url)
    {
        // Официальный contentIdParam принимает slug-UUID и извлекает часть после последнего '-'.
        var segment = url.GetSegment(2);
        var id = segment[(segment.LastIndexOf('-') + 1)..];
        if (string.IsNullOrWhiteSpace(id) || id.Any(ch => !char.IsAsciiLetterOrDigit(ch)))
            throw new InvalidOperationException("Некорректная ссылка Яндекс Книг: отсутствует идентификатор издания.");
        return id;
    }

    public override bool IsSameUrl(Uri url)
    {
        return base.IsSameUrl(url) && Paths.Any(path => string.Equals(url.GetSegment(1), path, StringComparison.InvariantCultureIgnoreCase));
    }

    public override Task Authorize()
    {
        var session = Config.Options.SiteSession;
        _browserCookies = null;
        _apiToken = null;
        Config.Client.DefaultRequestHeaders.Remove("auth-token");
        if (session?.Matches(BooksYandexSession.Kind, SystemUrl) == true)
        {
            BooksYandexSession.ValidateCookieHeader(session.AccessToken);
            _browserCookies = session.AccessToken;
            return Task.CompletedTask;
        }
        var token = session?.Matches("yandex", SystemUrl) == true ? session.AccessToken : Config.Options.Login ?? Config.Options.Password;
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new Exception("Не указан авторизационный token.");
        }

        _apiToken = token;
        return Task.CompletedTask;
    }

    protected Uri ApiUri(string path) => new((_browserCookies == null ? "https://api.bookmate.ru" : BooksYandexSession.ProxyBase) + path);

    protected async Task<HttpResponseMessage> ApiGetAsync(string path,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ApiUri(path));
        if (_browserCookies != null)
        {
            if (request.RequestUri.Scheme != "https" || request.RequestUri.IdnHost != "books.yandex.ru" ||
                !request.RequestUri.IsDefaultPort || !request.RequestUri.AbsolutePath.StartsWith("/node-api/p/", StringComparison.Ordinal))
                throw new InvalidOperationException("Недопустимый адрес API Яндекс Книг.");
            request.Headers.Add("Cookie", _browserCookies);
        }
        else if (!string.IsNullOrWhiteSpace(_apiToken)) request.Headers.Add("auth-token", _apiToken);
        return await Config.Client.SendAsync(request, completion, Config.CancellationToken);
    }

    protected async Task<T> ApiJsonAsync<T>(string path)
    {
        using var response = await ApiGetAsync(path);
        response.EnsureDownloadSuccess();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: Config.CancellationToken);
    }

    public override async Task<Book> Get(Uri url)
    {
        var id = GetId(url);

        var path = url.GetSegment(1);
        url = SystemUrl.MakeRelativeUri($"/{path}/{id}");

        var bookResponse = await GetBookResponse(path, id);
        if (bookResponse.AudioBook != null && bookResponse.Book == null && !Config.Options.AllowAudioDownload && !Config.Options.NoChapters)
            throw new AudioDownloadNotAllowedException();
        var details = (BookmateBookBase)bookResponse.Book ?? (BookmateBookBase)bookResponse.AudioBook ?? bookResponse.Comicbook;

        var book = new Book(url)
        {
            Cover = await GetCover(details),
            Title = details.Title,
            Author = GetAuthor(details),
            Annotation = details.Annotation,
            Lang = details.Language,
            Narrators = (bookResponse.AudioBook?.Narrators ?? []).Where(person => !string.IsNullOrWhiteSpace(person?.Name)).Select(person => person.Name).ToArray(),
            AudioDurationSeconds = AudioFiles.ValidDuration(bookResponse.AudioBook?.DurationSeconds),
        };

        book.Chapters = await FillChapters(book, bookResponse);

        return book;
    }

    protected virtual Task<IEnumerable<Chapter>> FillChapters(Book book, BooksYandexResponse response)
    {
        return Task.FromResult<IEnumerable<Chapter>>([]);
    }

    private async Task<BooksYandexResponse> GetBookResponse(string path, string id)
    {
        try
        {
            using var response = await ApiGetAsync($"/api/v5/{path}/{id}");
            // У старых ссылок на сериал карточка может оставаться в books. Только 404 допускает
            // этот запасной маршрут; ограничение запросов/отказ входа не вызывают второй запрос.
            if (response.StatusCode == HttpStatusCode.NotFound && path == "serials")
            {
                using var fallback = await ApiGetAsync($"/api/v5/books/{id}");
                fallback.EnsureDownloadSuccess();
                var series = await fallback.Content.ReadFromJsonAsync<BooksYandexResponse>(cancellationToken: Config.CancellationToken);
                if (series?.Book == null) throw new InvalidOperationException("Яндекс Книги не вернули карточку сериала.");
                return series;
            }
            response.EnsureDownloadSuccess();
            var booksYandexResponse = await response.Content.ReadFromJsonAsync<BooksYandexResponse>(cancellationToken: Config.CancellationToken);
            if (booksYandexResponse?.Book == null && booksYandexResponse?.AudioBook == null && booksYandexResponse?.Comicbook == null)
                throw new InvalidOperationException("Яндекс Книги не вернули карточку издания. Проверьте доступ и ссылку.");
            // Аудиокнига — самостоятельное издание. Не подменяем её связанным текстом.
            return booksYandexResponse;
        }
        catch (HttpRequestException ex)
        {
            if (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new Exception("Авторизационный токен невалиден. Требуется обновление");
            }

            throw;
        }
    }

    private Task<TempFile> GetCover(BookmateBookBase book)
    {
        var url = book.Cover?.Large ?? book.Cover?.Small;
        return !string.IsNullOrWhiteSpace(url) ? SaveImage(SystemUrl.MakeRelativeUri(url)) : Task.FromResult(default(TempFile));
    }

    private Author GetAuthor(BookmateBookBase book)
    {
        var author = book.GetAuthor();
        if (author == null) return new Author("BooksYandex");
        var url = string.IsNullOrWhiteSpace(author.Uuid) ? null : SystemUrl.MakeRelativeUri($"/authors/{author.Uuid}");
        return new Author(author.Name, url);
    }
}
