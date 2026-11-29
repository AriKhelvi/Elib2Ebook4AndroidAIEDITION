using System.Net;
using System.Net.Http.Json;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Misc;
using Elib2Ebook.ExternalServices.BooksYandex.Types;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.ExternalServices.BooksYandex.Getters;

public class BooksYandexBooksGetter(BookGetterConfig config) : BooksYandexGetterBase(config)
{
    protected override string[] Paths => ["books", "audiobooks", "serials"];

    protected override async Task<IEnumerable<Chapter>> FillChapters(Book book, BooksYandexResponse response)
    {
        var audioBook = response.AudioBook != null && response.Book == null;
        if (audioBook) book.ContentKind = BookContentKind.Audio;
        if (Config.Options.NoChapters) return [];
        if (audioBook)
        {
            book.AudioTracks = await GetAudio(response);
            return [];
        }
        if (Config.Options.HasAdditionalType(AdditionalTypeEnum.Audio))
        {
            book.AdditionalFiles.Add(AdditionalTypeEnum.Audio, (await GetAudio(response)).Select(track => track.File));
        }

        var id = response.Book?.UUID ?? response.AudioBook?.LinkedBooks?.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(id))
        {
            return [];
        }

        if (response.Book?.SourceType == "serial")
        {
            return await GetFromSerial(book, id);
        }

        var requestUri = ApiUri($"/api/v5/books/{id}/content/v4");
        using var epubResponse = await ApiGetAsync($"/api/v5/books/{id}/content/v4");
        epubResponse.EnsureDownloadSuccess();
        if (epubResponse.StatusCode == HttpStatusCode.OK)
        {
            var epubFile = await TempFile.Create(
                requestUri,
                Config.TempFolder.Path,
                epubResponse.Content.Headers.ContentDisposition.FileName.Trim('\"'),
                await epubResponse.Content.ReadAsStreamAsync());

            if (epubFile != null && Config.Options.HasAdditionalType(AdditionalTypeEnum.Books))
            {
                book.AdditionalFiles.Add(AdditionalTypeEnum.Books, epubFile);
            }

            return await FillChaptersFromEpub(epubFile);
        }

        return [];
    }

    private async Task<IEnumerable<Chapter>> GetFromSerial(Book book, string id)
    {
        var episodes = await GetEpisodes(id);

        var result = new List<Chapter>();

        foreach (var episode in episodes)
        {
            if (!episode.CanBeRead)
            {
                Config.Logger.LogWarning($"Эпизод «{episode.Title}» недоступен в Яндекс Книгах и не включён в книгу");
                continue;
            }
            Config.Logger.LogInformation($"Загружаю эпизод {episode.Title.CoverQuotes()}");

            var requestUri = ApiUri($"/api/v5/books/{episode.Uuid}/content/v4");
            using var epubResponse = await ApiGetAsync($"/api/v5/books/{episode.Uuid}/content/v4");
            epubResponse.EnsureDownloadSuccess();

            var epubFile = await TempFile.Create(
                requestUri,
                Config.TempFolder.Path,
                epubResponse.Content.Headers.ContentDisposition.FileName.Trim('\"'),
                await epubResponse.Content.ReadAsStreamAsync());

            if (epubFile != null && Config.Options.HasAdditionalType(AdditionalTypeEnum.Books))
            {
                book.AdditionalFiles.Add(AdditionalTypeEnum.Books, epubFile);
            }

            var episodeChapters = await FillChaptersFromEpub(epubFile);

            var chapter = new Chapter
            {
                Title = episode.Title, Content = string.Join(Environment.NewLine, episodeChapters.Select(c => c.Content)), Images = episodeChapters.SelectMany(c => c.Images)
            };

            result.Add(chapter);
        }

        return result;
    }

    private async Task<IEnumerable<BooksYandexEpisode>> GetEpisodes(string id)
    {
        try
        {
            var result = new List<BooksYandexEpisode>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            for (var i = 1;; i++)
            {
                var response = await ApiJsonAsync<BooksYandexEpisodes>($"/api/v5/books/{id}/episodes?page={i}");
                if (response?.Episodes == null)
                    throw new InvalidOperationException("Яндекс Книги не вернули список эпизодов. Неполная книга не будет сохранена.");
                if (response.Episodes.Length == 0)
                {
                    break;
                }

                var added = 0;
                foreach (var episode in response.Episodes)
                {
                    if (string.IsNullOrWhiteSpace(episode.Uuid))
                        throw new InvalidOperationException("Яндекс Книги вернули эпизод без идентификатора");
                    if (!seen.Add(episode.Uuid)) continue;
                    result.Add(episode);
                    added++;
                }
                if (added == 0)
                    throw new InvalidOperationException("Яндекс Книги повторили страницу эпизодов. Неполная книга не будет сохранена.");
            }

            return result;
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

    private async Task<List<AudioTrack>> GetAudio(BooksYandexResponse bookResponse)
    {
        var result = new List<AudioTrack>();
        var id = bookResponse.AudioBook?.UUID ?? bookResponse.Book?.LinkedAudio?.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(id))
        {
            return result;
        }

        var playlist = await GetPlayList(id);

        if (playlist?.Tracks is not { Length: > 0 })
            throw new InvalidOperationException("Яндекс Книги не вернули аудиотреки. Проверьте доступ к аудиокниге.");
        var tracks = playlist.Tracks;
        if (tracks.Any(track => track?.Number != null || track?.Availability != null || track?.Url != null))
        {
            if (tracks.Any(track => track?.Number == null || track.Availability != "available"))
                throw new InvalidOperationException("В Яндекс Книгах доступны не все аудиотреки целиком. Проверьте подписку или покупку; неполный ZIP не будет сохранён.");
            tracks = tracks.OrderBy(track => track.Number).ToArray();
            if (tracks.Where((track, index) => track.Number != index + 1).Any())
                throw new InvalidOperationException("Яндекс Книги вернули неполный список аудиотреков. ZIP не будет сохранён.");
        }

        try
        {
            for (var i = 0; i < tracks.Length; i++)
            {
                Config.CancellationToken.ThrowIfCancellationRequested();
                var track = tracks[i];
                if (!Uri.TryCreate(track?.Url?.Hls ?? track?.Offline?.Max?.Url ?? track?.Offline?.Min?.Url, UriKind.Absolute, out var uri) ||
                    uri.Scheme is not ("https" or "http"))
                    throw new InvalidOperationException($"Яндекс Книги не вернули адрес аудиотрека {i + 1}. Неполный архив не будет сохранён.");
                long? expectedBytes = null;
                if (uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                {
                    var source = await BooksYandexAudioManifest.ResolveAsync(Config.Client, uri, Config.CancellationToken);
                    uri = source.Uri;
                    expectedBytes = source.Bytes;
                }
                var extension = Path.GetExtension(uri.AbsolutePath);
                var title = string.IsNullOrWhiteSpace(track.Title) ? $"Часть {i + 1}" : track.Title;
                Config.Logger.LogInformation("Загружаю аудиотрек {Number}/{Total}", i + 1, playlist.Tracks.Length);
                using var response = await Config.Client.SendWithTriesAsync(() => new HttpRequestMessage(HttpMethod.Get, uri),
                    cancellationToken: Config.CancellationToken, completionOption: HttpCompletionOption.ResponseHeadersRead);
                var file = await AudioFiles.SaveAsync(response, Config.TempFolder.Path,
                    $"audio-{Guid.NewGuid():N}{extension}", Config.CancellationToken, Config.Client.Timeout);
                if (expectedBytes is { } expected && new FileInfo(file.FilePath).Length != expected)
                {
                    file.Dispose();
                    throw new InvalidOperationException("Размер аудиотрека не совпадает с полным плейлистом Яндекс Книг. Неполный ZIP не будет сохранён.");
                }
                result.Add(new AudioTrack(i + 1, title, file) { DurationSeconds = AudioFiles.ValidDuration(track.Duration?.Seconds) });
                Config.Logger.LogInformation("Аудиотрек {Number}/{Total} загружен", i + 1, playlist.Tracks.Length);
            }
            return result;
        }
        catch
        {
            foreach (var track in result) track.File.Dispose();
            throw;
        }
    }

    private async Task<BooksYandexPlaylist> GetPlayList(string id)
    {
        try
        {
            return await ApiJsonAsync<BooksYandexPlaylist>($"/api/v5/audiobooks/{id}/playlists.json");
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
}
