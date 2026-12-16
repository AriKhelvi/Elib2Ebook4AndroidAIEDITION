using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.DomainServices.Misc;
using Elib2Ebook.ExternalServices.Litres.Types;
using Elib2Ebook.ExternalServices.Litres.Types.Requests;
using Elib2Ebook.ExternalServices.Litres.Types.Response;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.ExternalServices.Litres;

public partial class LitresGetter(BookGetterConfig config) : ImportedBookGetterBase(config), IBookEditionProvider, IBookSeriesProvider
{
    private const string SECRET_KEY = "AsAAfdV000-1kksn6591x:[}A{}<><DO#Brn`BnB6E`^s\"ivP:RY'4|v\"h/r^]";
    private const string APP = "13";

    protected override Uri SystemUrl => new("https://www.litres.ru");

    private static Uri GetShortUri(LitresArt art)
        => new($"https://catalit.litres.ru/pub/t/{art.Id}.fb3");

    private static long GetCurrentMilli()
    {
        var jan1970 = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var javaSpan = DateTime.UtcNow - jan1970;
        return (long)javaSpan.TotalMilliseconds / 1000;
    }

    public override async Task Init()
    {
        await base.Init();
        Config.Client.DefaultRequestHeaders.Add("app-id", "1");
    }

    private Uri GetFullUri(LitresArt art, string path, LitresFile file, string host = null)
    {
        var ts = GetCurrentMilli();

        var inputBytes = Encoding.ASCII.GetBytes($"{ts}:{art.Id}:{SECRET_KEY}");
        var hashBytes = MD5.HashData(inputBytes);

        // Текстовая книга
        if (art.ArtType != LitresArtTypeEnum.Audio)
        {
            var result = new Uri(
                $"https://{host ?? "catalit.litres.ru"}/pages/{path}?art={art.Id}&sid={_authData.Sid}&uilang=ru&libapp={APP}&timestamp={ts}&md5={Convert.ToHexString(hashBytes).ToLower()}");

            if (file == null)
            {
                return result.AppendQueryParameter("type", "fb3");
            }

            result = result.AppendQueryParameter("file", file.Id);
            if (!string.IsNullOrWhiteSpace(file.Extension))
            {
                result = result.AppendQueryParameter("type", file.Extension);
            }

            return result;
        }

        // Аудиокнига
        return new Uri(
            $"https://{host ?? "ios.litres.ru"}/pages/{path}/{art.Id}/{file.Id}.mp3?sid={_authData.Sid}&uilang=ru&libapp={APP}&timestamp={ts}&md5={Convert.ToHexString(hashBytes).ToLower()}");
    }

    private LitresAuthResponseData _authData;

    private LitresMe _me;

    public override async Task Authorize()
    {
        Config.Client.DefaultRequestHeaders.Remove("Session-Id");
        _authData = null;
        _me = null;
        Config.CancellationToken.ThrowIfCancellationRequested();
        if (Config.Options.SiteSession is { } browserSession)
        {
            if (!browserSession.Matches("litres", SystemUrl))
                throw new InvalidOperationException("Сохранённый сеанс предназначен для другого сайта.");
            SetSession(browserSession.AccessToken);
            try
            {
                _me = await ReadCurrentUser(allowExpiredSession: false);
                if (_me.Id <= 0)
                    throw new InvalidOperationException("Сеанс Литрес истёк. Войдите в выбранный аккаунт на сайте заново.");
                _authData = new LitresAuthResponseData { Sid = browserSession.AccessToken };
            }
            finally
            {
                if (_authData == null) Config.Client.DefaultRequestHeaders.Remove("Session-Id");
            }
            return;
        }
        if (!Config.HasCredentials)
        {
            Config.Logger.LogDebug("Литрес: анонимный режим, доступен официальный отрывок без сессии.");
            return;
        }

        // Кэш уменьшает число входов, но отсутствие прав на диск не должно мешать скачиванию.
        // На Android рабочая директория может быть корнем файловой системы, доступным только для чтения.
        var cacheFile = GetAuthCacheFile();
        try
        {
            var cached = await ReadAuthCache(cacheFile);
            if (IsValidSession(cached))
            {
                SetSession(cached.Sid);
                _me = await ReadCurrentUser(allowExpiredSession: true);
                if (_me != null)
                {
                    _authData = cached;
                    Config.Logger.LogDebug("Литрес: сохранённая сессия подтверждена.");
                    return;
                }
                Config.Logger.LogDebug("Литрес: сохранённая сессия больше не подтверждается, выполняю новый вход.");
            }

            // Старый SID нельзя отправлять вместе с новым логином и паролем.
            Config.Client.DefaultRequestHeaders.Remove("Session-Id");
            Config.Logger.LogDebug("Литрес: выполняю вход по сохранённым учётным данным.");
            using var content = JsonContent.Create(new LitresAuthData
            {
                Login = Config.Options.Login,
                Password = Config.Options.Password,
            });
            using var response = await Config.Client.PostAsync(
                "https://api.litres.ru/foundation/api/auth/login", content, Config.CancellationToken);
            Config.Logger.LogDebug("Литрес: ответ входа HTTP {Status}.", (int)response.StatusCode);
            response.EnsureDownloadSuccess();
            var auth = await ReadAuthResponse<LitresAuthResponseData>(response);
            if (!string.IsNullOrWhiteSpace(auth?.Error) || !IsValidSession(auth?.Payload?.Data))
                throw new InvalidOperationException("Литрес не подтвердил вход. Проверьте логин и пароль.");

            SetSession(auth.Payload.Data.Sid);
            _me = await ReadCurrentUser(allowExpiredSession: false);
            _authData = auth.Payload.Data;
            Config.Logger.LogDebug("Литрес: новый вход и профиль подтверждены.");
            await WriteAuthCache(cacheFile, _authData);
        }
        finally
        {
            if (_authData == null)
                Config.Client.DefaultRequestHeaders.Remove("Session-Id");
        }
    }

    private static bool IsValidSession(LitresAuthResponseData auth)
        => !string.IsNullOrWhiteSpace(auth?.Sid) && !auth.Sid.Any(char.IsControl);

    private void SetSession(string sid)
    {
        Config.Client.DefaultRequestHeaders.Remove("Session-Id");
        Config.Client.DefaultRequestHeaders.Add("Session-Id", sid);
    }

    private async Task<LitresMe> ReadCurrentUser(bool allowExpiredSession)
    {
        using var response = await Config.Client.GetAsync(
            "https://api.litres.ru/foundation/api/users/me/detailed", Config.CancellationToken);
        Config.Logger.LogDebug("Литрес: проверка профиля HTTP {Status}, сохранённая сессия: {Cached}.",
            (int)response.StatusCode, allowExpiredSession);
        if (allowExpiredSession && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return null;

        // 429, 5xx и сетевые ошибки не означают, что SID истёк. Не делаем лишний вход.
        response.EnsureDownloadSuccess();
        var me = await ReadAuthResponse<LitresMe>(response);
        if (string.IsNullOrWhiteSpace(me?.Error) && me?.Payload?.Data != null)
            return me.Payload.Data;
        if (allowExpiredSession)
            return null;
        throw new InvalidOperationException("Литрес не подтвердил сессию после входа. Попробуйте позже.");
    }

    private async Task<LitresStaticResponse<T>> ReadAuthResponse<T>(HttpResponseMessage response)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<LitresStaticResponse<T>>(cancellationToken: Config.CancellationToken);
        }
        catch (JsonException)
        {
            // Тело ответа и исходное исключение могут содержать пароль или SID.
            throw new InvalidOperationException("Литрес вернул некорректный ответ при проверке входа. Попробуйте позже.");
        }
    }

    private string GetAuthCacheFile()
    {
        try
        {
            var directory = Config.Options.AuthCachePath;
            if (directory == null)
            {
                var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(localData) || !Path.IsPathFullyQualified(localData))
                    return null;
                directory = Path.Combine(localData, "Elib2Ebook", "auth-cache");
            }
            if (string.IsNullOrWhiteSpace(directory))
                return null;

            // Логин не попадает в имя файла и не может превратиться в путь за пределами кэша.
            var account = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Config.Options.Login))).ToLowerInvariant();
            return Path.Combine(Path.GetFullPath(directory), "litres-" + account + ".json");
        }
        catch (Exception error) when (IsCacheError(error))
        {
            LogCacheUnavailable();
            return null;
        }
    }

    private async Task<LitresAuthResponseData> ReadAuthCache(string path)
    {
        if (path == null) return null;
        try
        {
            var json = await File.ReadAllTextAsync(path, Config.CancellationToken);
            var cached = JsonSerializer.Deserialize<LitresAuthResponseData>(json);
            Config.Logger.LogDebug("Литрес: кэш прочитан, непустая сессия: {Valid}.", IsValidSession(cached));
            return cached;
        }
        catch (FileNotFoundException) { Config.Logger.LogDebug("Литрес: сохранённой сессии пока нет."); return null; }
        catch (DirectoryNotFoundException) { Config.Logger.LogDebug("Литрес: папки сохранённых сессий пока нет."); return null; }
        catch (JsonException) { Config.Logger.LogDebug("Литрес: повреждённый кэш сессии будет заменён после входа."); return null; }
        catch (Exception error) when (IsCacheError(error))
        {
            LogCacheUnavailable();
            return null;
        }
    }

    private async Task WriteAuthCache(string path, LitresAuthResponseData auth)
    {
        if (path == null) return;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(auth), Config.CancellationToken);
            Config.CancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
            Config.Logger.LogDebug("Литрес: проверенная сессия сохранена для следующих запусков.");
        }
        catch (Exception error) when (IsCacheError(error))
        {
            LogCacheUnavailable();
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (IsCacheError(error)) { }
        }
    }

    private static bool IsCacheError(Exception error)
        => error is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or ArgumentException or NotSupportedException;

    private void LogCacheUnavailable()
        => Config.Logger.LogWarning("Литрес: кэш сессии недоступен. Вход работает без сохранения сессии.");

    private async Task<T> GetResponse<T>(Uri url)
    {
        using var resp = await Config.Client.GetWithTriesAsync(url);
        if (resp == null)
        {
            return default;
        }

        resp.EnsureDownloadSuccess();
        var body = await resp.Content.ReadAsStringAsync(Config.CancellationToken);
        return body.Deserialize<LitresStaticResponse<T>>().Payload.Data;
    }

    public override async Task<Book> Get(Uri url)
    {
        Config.CancellationToken.ThrowIfCancellationRequested();
        var bookId = GetBookId(url);

        var art = await GetResponse<LitresArt>($"https://api.litres.ru/foundation/api/arts/{bookId}".AsUri());
        if (art.ArtType == LitresArtTypeEnum.Audio && !Config.Options.AllowAudioDownload && !Config.Options.NoChapters)
            throw new AudioDownloadNotAllowedException();

        var book = new Book(SystemUrl.MakeRelativeUri(bookId))
        {
            Cover = await GetCover(art.Cover),
            Title = art.Title,
            Author = await GetAuthor(art),
            CoAuthors = await GetCoAuthors(art),
            Annotation = art.Annotation,
            Lang = art.Language,
            Seria = GetSeria(art)
        };

        if (art.ArtType == LitresArtTypeEnum.Audio)
        {
            book.ContentKind = BookContentKind.Audio;
            book.Narrators = (art.Persons ?? []).Where(person => person?.Role == "reader" && !string.IsNullOrWhiteSpace(person.FullName))
                .Select(person => person.FullName).ToArray();
            book.AudioDurationSeconds = AudioFiles.ValidDuration(art.AdditionalInfo?.PagesOrSeconds);
            try
            {
                if (!Config.Options.NoChapters) book.AudioTracks = await GetAudioTracks(art);
            }
            catch
            {
                book.Dispose();
                throw;
            }
            return book;
        }

        await FillAdditional(book, art);
        // Связанные издания не должны подменять основной текст, даже если у них тоже есть FB3.
        var fb3File = book.AdditionalFiles.Get(AdditionalTypeEnum.Books).FirstOrDefault(f => f.Extension == ".fb3");
        if (Config.Options.Additional)
        {
            foreach (var linked in art.LinkedArts ?? [])
            {
                var type = linked.ArtType == LitresArtTypeEnum.Audio ? AdditionalTypeEnum.Audio : AdditionalTypeEnum.Books;
                if (linked.Id == art.Id || !Config.Options.HasAdditionalType(type)) continue;
                try
                {
                    await FillAdditional(book, linked);
                }
                catch (OperationCanceledException) { throw; }
                catch (InvalidOperationException) when (linked.ArtType == LitresArtTypeEnum.Audio)
                {
                    Config.CancellationToken.ThrowIfCancellationRequested();
                    Config.Logger.LogWarning("ЛитРес: не удалось получить все дорожки связанной аудиокниги {Id}. Аудио пропущено, основной текст будет обработан отдельно.", linked.Id);
                }
                catch (HttpRequestException error)
                {
                    Config.CancellationToken.ThrowIfCancellationRequested();
                    Config.Logger.LogWarning("Литрес: связанное дополнение {Id} недоступно (HTTP {Status}); основной файл будет обработан отдельно.",
                        linked.Id, error.StatusCode.HasValue ? (int)error.StatusCode.Value : 0);
                }
                catch (IOException)
                {
                    Config.CancellationToken.ThrowIfCancellationRequested();
                    Config.Logger.LogWarning("Литрес: не удалось прочитать или сохранить связанное дополнение {Id}; основной файл будет обработан отдельно.", linked.Id);
                }
            }
        }

        if (fb3File == null)
        {
            Config.Logger.LogInformation("Нет файла fb3. Сформировать файл книги невозможно");
        }
        else
        {
            try
            {
                await using var stream = fb3File.GetStream();
                var litresBook = await GetBook(stream);
                book.Chapters = await FillChapters(litresBook, art.Title);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                Config.Logger.LogInformation($"Не удалось обработать оригинальный файл {fb3File.FullName}");
            }
        }

        Config.CancellationToken.ThrowIfCancellationRequested();
        // Ошибка выбора главы не должна попасть в обработчик ошибок разбора FB3.
        ApplyImportedRange(book);
        return book;
    }

    private async Task FillAdditional(Book book, LitresArt art)
    {
        if (art.ArtType == LitresArtTypeEnum.Audio && _authData != null && Config.Options.HasAdditionalType(AdditionalTypeEnum.Audio))
        {
            book.AdditionalFiles.Add(AdditionalTypeEnum.Audio, (await GetAudioTracks(art)).Select(track => track.File));
            return;
        }
        if (_authData == null && art.ArtType == LitresArtTypeEnum.Audio)
        {
            Config.Logger.LogWarning("Литрес: аудиокнига {Id} пропущена: для загрузки нужен вход; анонимный аудиоотрывок загрузчиком не поддерживается.", art.Id);
            return;
        }
        if (_authData != null)
        {
            var type = art.ArtType == LitresArtTypeEnum.Audio ? AdditionalTypeEnum.Audio : AdditionalTypeEnum.Books;

            if (Config.Options.HasAdditionalType(type))
            {
                var files = await GetResponse<LitresFiles[]>($"https://api.litres.ru/foundation/api/arts/{art.Id}/files/grouped".AsUri());

                foreach (var file in files.SelectMany(f => f.Files))
                {
                    using var fileResponse = await GetFileResponse(art, file);
                    if (fileResponse != null)
                    {
                        var tempFile = await CreateTempFile(fileResponse, art.Id);
                        book.AdditionalFiles.Add(art.ArtType != LitresArtTypeEnum.Audio ? AdditionalTypeEnum.Books : AdditionalTypeEnum.Audio, tempFile);
                    }
                }
            }
            else if (art.ArtType != LitresArtTypeEnum.Audio)
            {
                using var fileResponse = await GetFileResponse(art, null);
                if (fileResponse != null)
                {
                    var tempFile = await CreateTempFile(fileResponse, art.Id);
                    book.AdditionalFiles.Add(AdditionalTypeEnum.Books, tempFile);
                }
            }
        }

        if (art.ArtType != LitresArtTypeEnum.Audio && (_authData == null || book.AdditionalFiles.Get(AdditionalTypeEnum.Books).Count == 0))
        {
            using var fileResponse = await GetShortBook(art);
            if (fileResponse != null)
            {
                book.AdditionalFiles.Add(AdditionalTypeEnum.Books, await CreateTempFile(fileResponse, art.Id));
            }
        }
    }

    private async Task<List<AudioTrack>> GetAudioTracks(LitresArt art)
    {
        if (_authData == null)
            throw new InvalidOperationException("Для загрузки аудиокниги ЛитРес войдите в аккаунт с доступом к ней. Анонимный аудиофрагмент пока не поддерживается.");
        var groups = await GetResponse<LitresFiles[]>($"https://api.litres.ru/foundation/api/arts/{art.Id}/files/grouped".AsUri());
        var group = SelectAudioGroup(groups);
        var files = group.Files;
        Config.Logger.LogDebug("ЛитРес: групп файлов {Groups}, выбран набор {Type}, аудиотреков {Count}",
            groups.Length, group.FileType ?? "mp3", files.Length);
        var tracks = new List<AudioTrack>();
        try
        {
            for (var i = 0; i < files.Length; i++)
            {
                Config.CancellationToken.ThrowIfCancellationRequested();
                Config.Logger.LogInformation("Загружаю аудиотрек {Number}/{Total}", i + 1, files.Length);
                using var response = await GetFileResponse(art, files[i]);
                if (response == null)
                    throw new InvalidOperationException($"ЛитРес не предоставил аудиотрек {i + 1} из {files.Length}. Проверьте доступ; неполный архив не будет сохранён.");
                var file = await AudioFiles.SaveAsync(response, Config.TempFolder.Path,
                    $"audio-{Guid.NewGuid():N}.mp3", Config.CancellationToken, Config.Client.Timeout);
                tracks.Add(new AudioTrack(i + 1, $"Часть {i + 1}", file));
                Config.Logger.LogInformation("Аудиотрек {Number}/{Total} загружен", i + 1, files.Length);
            }
            return tracks;
        }
        catch
        {
            foreach (var track in tracks) track.File.Dispose();
            throw;
        }
    }

    private static LitresFiles SelectAudioGroup(LitresFiles[] groups)
    {
        if (groups == null || groups.Any(group => group == null))
            throw new InvalidOperationException("ЛитРес вернул неполный список аудиофайлов. Архив не будет сохранён.");

        // /files/grouped перечисляет и другие представления той же книги. Даже у ZIP,
        // M4B и ознакомительного фрагмента extension бывает null. Выбираем один набор
        // дорожек до запросов файлов, сохраняя порядок ЛитРес, а не порядок их ID.
        var selected = groups.FirstOrDefault(group => group.FileType == "standard_quality_mp3")
            ?? groups.FirstOrDefault(group => Regex.IsMatch(group.FileType ?? "", @"\Astandard_quality_mp3_[0-9]+kbps\z"));
        // Совместимость со старым списком пар id/extension без группировки и имён.
        if (groups is [{ FileType: null, Files: { Length: > 0 } } legacy] &&
            legacy.Files.All(file => file is { FileName: null, Extension: not null } &&
                file.Extension.TrimStart('.').Equals("mp3", StringComparison.OrdinalIgnoreCase)))
            selected = legacy;
        if (selected == null)
            throw new InvalidOperationException("ЛитРес не предоставил полную аудиокнигу в виде отдельных MP3-треков. Проверьте доступ к книге.");

        var files = selected.Files;
        if (files is not { Length: > 0 } || files.Any(file => !IsAudioPart(file)) ||
            files.DistinctBy(file => file.Id).Count() != files.Length)
            throw new InvalidOperationException("ЛитРес вернул неполный или противоречивый список MP3-треков. Архив не будет сохранён.");

        // Одинаковая группа может повторяться, но разные списки нельзя склеивать или обрезать.
        foreach (var other in groups.Where(group => group != selected && group.FileType == selected.FileType))
        {
            if (other.Files == null || !other.Files.Select(file => file?.Id ?? 0).SequenceEqual(files.Select(file => file.Id)))
                throw new InvalidOperationException("ЛитРес вернул разные списки треков одного качества. Архив не будет сохранён.");
        }
        return selected;
    }

    private static bool IsAudioPart(LitresFile file)
    {
        if (file is not { Id: > 0 }) return false;
        if (!string.IsNullOrWhiteSpace(file.Extension) &&
            !file.Extension.TrimStart('.').Equals("mp3", StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrWhiteSpace(file.FileName) &&
            !file.FileName.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)) return false;
        return string.IsNullOrWhiteSpace(file.Mime) ||
            file.Mime.Trim().ToLowerInvariant() is "audio/mpeg" or "audio/mp3" or "application/octet-stream";
    }

    private async Task<TempFile> CreateTempFile(HttpResponseMessage response, long artId)
    {
        // Разные издания могут вернуть одинаковое имя файла; дополнение не должно затереть основной FB3.
        var directory = Path.Combine(Config.TempFolder.Path, "litres-" + artId);
        Directory.CreateDirectory(directory);
        var serverName = response.Content.Headers.ContentDisposition?.FileName?.Trim('\"');
        if (string.IsNullOrWhiteSpace(serverName)) serverName = response.RequestMessage.RequestUri.GetFileName();
        // FullName используется и при экспорте: одной изоляции временных папок недостаточно.
        var fileName = artId + "-" + Path.GetFileName(serverName.Replace('\\', '/')).RemoveInvalidChars();
        return await TempFile.Create(
            response.RequestMessage.RequestUri,
            directory,
            fileName,
            await response.Content.ReadAsStreamAsync(Config.CancellationToken));
    }

    private static string GetBookId(Uri url)
    {
        var art = url.GetQueryParameter("art");
        if (!string.IsNullOrWhiteSpace(art))
        {
            return art;
        }

        art = url.GetSegment(url.Segments.Length - 1).Split("-").Last();
        if (long.TryParse(art, out _))
        {
            return art;
        }

        throw new Exception("Не удалось определить artId");
    }

    private Seria GetSeria(LitresArt art)
    {
        return art
            .Sequences
            .Select(s => new Seria
            {
                Name = s.Name, Url = SystemUrl.MakeRelativeUri("serii-knig/").AppendQueryParameter("id", s.Id), Number = s.SequenceNumber
            }).FirstOrDefault();
    }

    private async Task<Author> GetAuthor(LitresArt art)
    {
        var person = art.Persons.FirstOrDefault(a => a.Role == "author");
        var author = person == null ? null : await GetResponse<LitresPerson<long>>($"https://api.litres.ru/foundation/api/persons/{person.Id}".AsUri());
        return author == null ?
            new Author("Litres") :
            new Author(author.FullName, SystemUrl.MakeRelativeUri(author.Url));
    }

    private async Task<IEnumerable<Author>> GetCoAuthors(LitresArt art)
    {
        var result = new List<Author>();
        foreach (var person in art.Persons.Where(a => a.Role == "author").Skip(1))
        {
            var author = person == null ? null : await GetResponse<LitresPerson<long>>($"https://api.litres.ru/foundation/api/persons/{person.Id}".AsUri());
            if (author != null)
            {
                result.Add(new Author(author.FullName, SystemUrl.MakeRelativeUri(author.Url)));
            }
        }

        return result;
    }

    private Task<TempFile> GetCover(string imagePath)
    {
        return !string.IsNullOrWhiteSpace(imagePath) ? SaveImage(SystemUrl.MakeRelativeUri(imagePath)) : Task.FromResult(default(TempFile));
    }

    private async Task<IEnumerable<Chapter>> FillChapters(LitresBook book, string title)
    {
        var result = new List<Chapter>();
        if (Config.Options.NoChapters)
        {
            return result;
        }

        // FB3 сохраняет заголовки недоступных глав, заменяя их текст явным <clipped/>.
        // Это штатный ознакомительный фрагмент, а не потеря текста при скачивании.
        // Маркер возможен и в ответе маршрута полной книги: всегда предупреждаем о сокращении.
        if (book.Content.QuerySelector("clipped") != null)
            Config.Logger.LogWarning("ЛитРес: файл FB3 содержит отметки сокращения текста. Будет сохранён ознакомительный фрагмент; это не полная книга.");
        var notes = new Fb3Notes(book.Content);
        var clippedPlaceholders = 0;
        foreach (var section in book.Content.QuerySelectorAll("section").ToArray())
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            if (section.QuerySelector("> section") != null || section.Ancestors("notes").Any())
            {
                continue;
            }

            // В названии главы хранится только текст. Ссылки из заголовка покажем перед первым абзацем.
            var titleNotes = section.QuerySelector("title")?.Descendants("note").ToArray() ?? [];
            foreach (var reference in titleNotes) reference.Remove();
            var chapter = new Chapter
            {
                Title = (section.GetTextBySelector("title") ?? title).ReplaceNewLine()
            };

            var explicitlyClipped = section.QuerySelector("clipped") != null;
            section.RemoveNodes("title, clipped");
            chapter.Images = await GetImages(section, book);
            // Проверяем текст до добавления примечаний. Номер сноски сам по себе не заменяет главу.
            var empty = !chapter.Images.Any() && !section.Descendants().Any(n =>
                n.NodeType == HtmlNodeType.Text && !string.IsNullOrWhiteSpace(WebUtility.HtmlDecode(n.InnerText))
                && !n.Ancestors("note").Any());
            if (explicitlyClipped && empty)
            {
                clippedPlaceholders++;
                continue;
            }
            // Частично доступную главу сохраняем. Пустую главу без <clipped/> оставляем
            // общей проверке полноты, чтобы настоящий сбой по-прежнему останавливал загрузку.
            if (!empty)
            {
                var images = chapter.Images.ToList();
                foreach (var body in notes.Attach(section, titleNotes))
                    if (body.Descendants("img").Any()) images.AddRange(await GetImages(body, book));
                chapter.Images = images;
            }
            chapter.Content = empty ? string.Empty : section.InnerHtml;
            result.Add(chapter);
        }

        if (notes.Missing > 0)
            Config.Logger.LogWarning("ЛитРес: для некоторых ссылок ({Count}) не удалось определить текст сноски. В книге остались их обозначения.", notes.Missing);
        Config.Logger.LogDebug("ЛитРес: перенесено сносок из FB3 — {Count}", notes.Attached);
        if (clippedPlaceholders > 0)
            Config.Logger.LogDebug("ЛитРес: исключено пустых глав с отметкой clipped={Clipped}; доступных глав={Available}",
                clippedPlaceholders, result.Count);
        return result;
    }

    private async Task<IEnumerable<TempFile>> GetImages(HtmlNode doc, LitresBook book)
    {
        var images = new List<TempFile>();
        foreach (var img in doc.QuerySelectorAll("img"))
        {
            var path = img.Attributes["src"]?.Value;
            if (Config.Options.NoImage || string.IsNullOrWhiteSpace(path))
            {
                img.Remove();
                continue;
            }

            if (!book.Targets.TryGetValue(path, out var t))
            {
                img.Remove();
                continue;
            }

            if (t?.Content == null || t.Content.Length == 0)
            {
                img.Remove();
                continue;
            }

            var fileName = t.Target.Split("/").Last().Trim('/');
            var image = await TempFile.Create(null, Config.TempFolder.Path, fileName, t.Content);
            img.Attributes["src"].Value = image.FullName;
            images.Add(image);
        }

        return images;
    }

    private async Task<HttpResponseMessage> GetFileResponse(LitresArt art, LitresFile file)
    {
        var paths = new[]
        {
            "download_book_j", "download_book_subscr", "download_my_book_j"
        };

        var hosts = new List<string>
        {
            null, SystemUrl.Host
        };

        if (_me?.PartnerSubscriptions?.Subscriptions != null)
        {
            hosts.AddRange(
                _me.PartnerSubscriptions.Subscriptions.Where(s => s.IsActive && s.Type == (art.ArtType == LitresArtTypeEnum.Audio ? "audio" : "text")).Select(s => s.Host).Distinct());
        }

        if (_authData != null)
        {
            foreach (var host in hosts)
            {
                foreach (var path in paths)
                {
                    var uri = GetFullUri(art, path, file, host);
                    var response = await Config.Client.GetAsync(uri,
                        art.ArtType == LitresArtTypeEnum.Audio ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                        Config.CancellationToken);
                    // Сбой сервера или ограничение частоты не доказывают отсутствие покупки.
                    // Не продолжаем перебор и не подменяем полную книгу ознакомительным отрывком.
                    if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout ||
                        (int)response.StatusCode >= 500)
                    {
                        using (response) response.EnsureDownloadSuccess();
                    }
                    if (response.StatusCode == HttpStatusCode.OK && (art.ArtType == LitresArtTypeEnum.Audio || response.Headers.AcceptRanges.Count != 0))
                    {
                        Config.Logger.LogInformation(LogText.Clean($"Дополнительный файл доступен по ссылке {uri}"));
                        return response;
                    }
                    response.Dispose();
                }
            }
        }

        return null;
    }

    private async Task<HttpResponseMessage> GetShortBook(LitresArt art)
    {
        var shortUri = GetShortUri(art);
        Config.Logger.LogInformation(LogText.Clean($"Запрашиваю ознакомительный фрагмент по ссылке {shortUri}"));
        var response = await Config.Client.GetAsync(shortUri, Config.CancellationToken);
        try
        {
            response.EnsureDownloadSuccess();
            Config.Logger.LogWarning("ЛитРес: получен ознакомительный фрагмент. Полнота книги не подтверждена.");
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task<LitresBook> GetBook(Stream stream)
    {
        var result = new LitresBook();

        var map = new Dictionary<string, byte[]>();
        using var zip = new ZipArchive(stream);

        foreach (var entry in zip.Entries)
        {
            using var ms = new MemoryStream();
            await using var entryStream = entry.Open();
            await entryStream.CopyToAsync(ms, Config.CancellationToken);
            map[entry.FullName.Replace("fb3/", string.Empty)] = ms.ToArray();
        }

        foreach (var (key, value) in map)
        {
            if (key.EndsWith("body.xml"))
            {
                result.Content = Encoding.UTF8.GetString(value).AsXHtmlDoc();
            }
            else if (key.EndsWith("body.xml.rels"))
            {
                foreach (var r in Encoding.UTF8.GetString(value).AsXHtmlDoc().QuerySelectorAll("Relationship"))
                {
                    var id = r.Attributes["Id"]?.Value;
                    var target = r.Attributes["Target"]?.Value;
                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(target))
                    {
                        continue;
                    }

                    if (!map.TryGetValue(target, out var t))
                    {
                        continue;
                    }

                    result.Targets[id] = new LitresTarget
                    {
                        Id = id, Target = target, Content = t
                    };
                }
            }
        }

        return result;
    }
}
