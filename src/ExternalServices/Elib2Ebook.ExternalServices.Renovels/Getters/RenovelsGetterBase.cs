using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.ExternalServices.Renovels.Types;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.ExternalServices.Renovels.Getters;

public abstract class RenovelsGetterBase(BookGetterConfig config) : SinglePassGetterBase(config)
{
    private Uri _apiUrl => new($"https://api.{SystemUrl.Host}/");

    protected abstract string Segment { get; }

    protected abstract HtmlDocument GetChapterAsHtml(RenovelsChapter response);

    protected override string GetId(Uri url)
        => url.GetSegment(2);

    public override Task Init()
    {
        Config.Client.DefaultRequestHeaders.Add("User-Agent", "remanga/1.1.6 CFNetwork/1408.0.4 Darwin/22.5.0");
        Config.Client.DefaultRequestHeaders.Add("Referer", SystemUrl.ToString());
        return Task.CompletedTask;
    }

    public override async Task Authorize()
    {
        if (!Config.HasCredentials)
        {
            return;
        }

        var payload = new
        {
            user = Config.Options.Login, password = Config.Options.Password
        };

        var response = await Config.Client.PostAsJsonAsync("https://api.renovels.org/api/users/login/".AsUri(), payload);
        var data = await response.Content.ReadFromJsonAsync<RenovelsApiResponse<JsonNode>>();
        if (string.IsNullOrWhiteSpace(data.Message))
        {
            var auth = data.Content.Deserialize<RenovelsAuthResponse>();
            Config.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
            Config.Logger.LogInformation("Успешно авторизовались");
        }
        else
        {
            throw new Exception($"Не удалось авторизоваться. {data.Message}");
        }
    }

    public override async Task<Book> Get(Uri url)
    {
        var bookId = GetId(url);
        var content = await GetContent(bookId);

        var book = new Book(SystemUrl.MakeRelativeUri($"/{Segment}/{bookId}"))
        {
            Title = content.MainName ?? content.SecondaryName ?? content.AnotherName,
            Author = GetAuthor(content),
            Annotation = content.Description,
            Cover = await GetCover(content, url)
        };

        return await CompleteBookAsync(book, () => FillChapters(content, url));
    }

    private Author GetAuthor(RenovelsContent content)
    {
        if (content.Branches.Length == 0)
        {
            return new Author("Renovels");
        }

        if (content.Branches[0].Publishers.Length == 0)
        {
            return new Author("Renovels");
        }

        var author = content.Branches[0].Publishers[0];
        return new Author(author.Name, SystemUrl.MakeRelativeUri($"/team/{author.Dir}"));
    }

    private async Task<RenovelsContent> GetContent(string bookId)
    {
        var response = await Config.Client.GetFromJsonAsync<RenovelsContent>(_apiUrl.MakeRelativeUri($"/api/v2/titles/{bookId}/"));
        return response;
    }

    private async Task<IEnumerable<Chapter>> FillChapters(RenovelsContent content, Uri url)
    {
        var result = new List<Chapter>();
        if (Config.Options.NoChapters)
        {
            return result;
        }

        foreach (var ranobeChapter in await GetToc(content))
        {
            Config.Logger.LogInformation($"Загружаю главу {ranobeChapter.Title.CoverQuotes()}");

            var chapter = new Chapter();
            var doc = await GetChapter(ranobeChapter);

            chapter.Images = await GetImages(doc, url);
            chapter.Content = doc.DocumentNode.InnerHtml;
            chapter.Title = ranobeChapter.Title;

            result.Add(chapter);
        }

        return result;
    }

    private async Task<HtmlDocument> GetChapter(RenovelsChapter ranobeChapter)
    {
        var makeRelativeUri = _apiUrl.MakeRelativeUri($"/api/v2/titles/chapters/{ranobeChapter.Id}/");
        var response = await Config.Client.GetFromJsonAsync<RenovelsChapter>(makeRelativeUri);
        return GetChapterAsHtml(response);
    }

    private Task<TempFile> GetCover(RenovelsContent book, Uri bookUri)
    {
        var imagePath = book.Cover.GetValueOrDefault("high", null) ?? book.Cover.FirstOrDefault().Value;
        return !string.IsNullOrWhiteSpace(imagePath) ? SaveImage(bookUri.MakeRelativeUri(imagePath)) : Task.FromResult(default(TempFile));
    }

    private async Task<IEnumerable<RenovelsChapter>> GetToc(RenovelsContent content)
    {
        var result = new List<RenovelsChapter>();
        var seen = new Dictionary<int, RenovelsChapter>();
        if (content.Branches == null || content.Branches.Length == 0)
            throw new InvalidOperationException("Сайт не предоставил ветку перевода. Оглавление книги не получено.");

        for (var i = 1;; i++)
        {
            var uri = _apiUrl.MakeRelativeUri($"/api/v2/titles/chapters/?branch_id={content.Branches[0].Id}&ordering=-index&user_data=1&count=40&page={i}");
            var response = await Config.Client.GetFromJsonAsync<RenovelsTocResponse>(uri);
            if (response?.Results == null)
                throw new InvalidOperationException($"Сайт не предоставил страницу {i} оглавления. Неполная книга не будет сохранена.");
            var countBefore = seen.Count;
            foreach (var chapter in response.Results)
            {
                if (seen.TryAdd(chapter.Id, chapter)) result.Add(chapter);
                else
                {
                    // На пересечении страниц сохраняем первый порядок и название,
                    // но не теряем доступ, подтверждённый хотя бы одним вхождением.
                    var existing = seen[chapter.Id];
                    existing.IsPaid &= chapter.IsPaid;
                    if (chapter.IsBought == true) existing.IsBought = true;
                }
            }
            if (response.Results.Length > 0 && seen.Count == countBefore)
                throw new InvalidOperationException($"Сайт повторил страницу {i} оглавления. Загрузка остановлена, чтобы не сохранить дубли и неполную книгу.");

            if (response.Results.Length < 40)
            {
                result.Reverse();
                var available = new List<RenovelsChapter>();
                foreach (var chapter in SliceToc(result, c => c.Name))
                {
                    if (chapter.IsPaid && chapter.IsBought != true)
                        Config.Logger.LogWarning($"Глава «{chapter.Title}» не загружена: платная глава недоступна текущему аккаунту.");
                    else available.Add(chapter);
                }
                return available;
            }
        }
    }
}
