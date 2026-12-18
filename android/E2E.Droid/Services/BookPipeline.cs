// ============================================================================
// E2E для Android — конвейер скачивания одной книги через ядро Elib2Ebook (без MAUI)
// ----------------------------------------------------------------------------
// [AI-EDITION] Сгенерировано ИИ (Claude, Anthropic) под присмотром человека. Стабильность не гарантируется — см. android/README.md.
// ============================================================================
//
// Этот файл НЕ зависит от MAUI/Android, поэтому он же подключён в android/CoreSmoke и проверяется на ПК.
// Логика повторяет Program.cs консольной утилиты (src/Elib2EbookCli) и Home.razor веб-версии:
//
//   BookGetterConfig.GetDefault  → HttpClient с cookies, прокси, таймаутом (как в CLI)
//   GetterResolver.Create        → загрузчик нужного сайта по ссылке
//   getter.Init / Authorize      → подготовка сессии, вход по логину (если задан)
//   getter.GetPreview (NoChapters=true) → быстрое «превью»: название, автор, обложка — для карточки в интерфейсе.
//                                  Необязательное: обычные ошибки не роняют скачивание (HTTP 429 останавливает), а для сайтов, где
//                                  такой проход всё равно качает всю книгу, оно отключено (NoPreviewGetters)
//   getter.Get                   → полная книга. SinglePassGetterBase отдаёт карточку прямо из этого вызова.
//   BuilderProvider.Get(format)  → сборка EPUB/FB2/CBZ/TXT в рабочую папку задания
//   AdditionaFileBuilder         → доп. файлы (аудио, вложения), если включены в настройках
//
// Готовые файлы остаются в options.SavePath; копированием в «Загрузки» занимается DownloadManager.

using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Builders;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.DomainServices.Misc;
using Microsoft.Extensions.Logging;

namespace E2E.Droid.Services;

/// <summary>
/// Краткие сведения о книге для карточки на главном экране. Это отдельный «снимок», а не сам <see cref="Book"/>:
/// временные файлы книги (в том числе обложка) удаляются сразу после сборки, а карточка должна жить дольше.
/// </summary>
/// <param name="Cover">Обложка как есть (байты с сайта); null — обложки нет. Интерфейс показывает не её,
/// а уменьшенную копию файлом (см. CoverThumbnails) — без base64 и data:-URL.</param>
/// <param name="CoverMime">Тип картинки обложки (image/jpeg, image/png…); null — обложки нет.</param>
public sealed record BookPreview(
    string Url,
    string Title,
    string Author,
    string AuthorUrl,
    string Seria,
    string SeriaUrl,
    string Annotation,
    byte[] Cover,
    string CoverMime)
{
    /// <summary>Снимает данные с книги; обложка копируется байтами (временные файлы книги скоро удалятся).</summary>
    public static BookPreview From(Book book)
    {
        // Обложки бывают не у всех книг — тогда Cover == null и карточка покажет заглушку
        byte[] cover = null;
        string mime = null;
        var content = book.Cover?.Content;
        if (content is { Length: > 0 })
        {
            cover = content;
            // Тип картинки — по расширению временного файла; если не знаем — JPEG (декодер всё равно разберётся)
            mime = (book.Cover.Extension ?? string.Empty).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".webp" => "image/webp",
                ".gif" => "image/gif",
                ".svg" => "image/svg+xml",
                _ => "image/jpeg"
            };
        }

        // «Серия #3» — так же, как в ShortBook.razor веб-версии
        var seria = book.Seria == null
            ? null
            : book.Seria.Name + (string.IsNullOrWhiteSpace(book.Seria.Number) ? string.Empty : $" #{book.Seria.Number}");

        return new BookPreview(
            book.Url?.ToString(),
            book.Title,
            book.Author?.Name,
            book.Author?.Url?.ToString(),
            seria,
            book.Seria?.Url?.ToString(),
            book.Annotation,
            cover,
            mime);
    }
}

/// <summary>Сведения о скачанной книге для вкладки «Книги»: описание, сколько глав и до какой, обложка.</summary>
public sealed record BookInfo(
    string Url,
    string Title,
    string Author,
    string AuthorUrl,
    IReadOnlyList<string> CoAuthors,
    string SeriaName,
    string SeriaNumber,
    string SeriaUrl,
    string Annotation,
    int Chapters,
    string LastChapter,
    byte[] Cover)
{
    public bool IsAudio { get; init; }
    public int AudioTracks { get; init; }
    /// <summary>Аннотации бывают огромными (с картинками и стихами) — в историю кладём не больше этого.</summary>
    private const int MaxAnnotation = 8000;

    public static BookInfo From(Book book)
    {
        // Глава без текста (IsValid == false) не скачалась или вне выбранного диапазона
        var chapters = book.Chapters.Where(c => c.IsValid).ToList();
        var annotation = book.Annotation;
        if (annotation is { Length: > MaxAnnotation })
        {
            annotation = annotation[..MaxAnnotation] + "…";
        }

        return new BookInfo(
            book.Url?.ToString(),
            book.Title,
            book.Author?.Name,
            book.Author?.Url?.ToString(),
            (book.CoAuthors ?? []).Select(a => a.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList(),
            book.Seria?.Name,
            book.Seria?.Number,
            book.Seria?.Url?.ToString(),
            annotation,
            chapters.Count,
            chapters.LastOrDefault()?.Title,
            book.Cover?.Content is { Length: > 0 } cover ? cover : null)
        {
            IsAudio = book.ContentKind == BookContentKind.Audio,
            AudioTracks = book.AudioTracks?.Count ?? 0
        };
    }
}

/// <summary>Результат задания: сведения о книге (для истории) и список созданных файлов в рабочей папке.</summary>
public sealed record BookJobResult(BookInfo Info, string OutputDir, IReadOnlyList<string> Files)
{
    public string Title => Info.Title;

    public string Author => Info.Author;
}

/// <summary>
/// Тот же конвейер, что в Elib2EbookCli/Elib2EbookWeb: Init → Authorize → Get → Build по форматам.
/// Не зависит от MAUI, поэтому проверяется и на десктопе (android/CoreSmoke).
/// </summary>
public static class BookPipeline
{
    /// <summary>
    /// Загрузчики, у которых быстрый проход без глав (NoChapters) всё равно скачивает книгу целиком: файл книги,
    /// аудио или весь текст. Для них карточку до скачивания не показываем — иначе книга качалась бы дважды.
    /// Имена сверяет с загрузчиками ядра android/CoreSmoke: если в ядре класс переименуют, проверка упадёт.
    /// </summary>
    public static readonly IReadOnlySet<string> NoPreviewGetters = new HashSet<string>(StringComparer.Ordinal)
    {
        // NoChapters не проверяет вовсе — качает все посты
        "Elib2Ebook.ExternalServices.Boosty.BoostyGetter",
        // Сначала качают файл книги (epub, fb3), аудио или все эпизоды сериала и только потом смотрят на NoChapters
        "Elib2Ebook.ExternalServices.BooksYandex.Getters.BooksYandexBooksGetter",
        "Elib2Ebook.ExternalServices.Litres.LitresGetter",
        "Elib2Ebook.ExternalServices.MyBook.MyBookGetter",
        // Весь текст книги приходит одним запросом (/reader/blocks) ещё до проверки NoChapters
        "Elib2Ebook.ExternalServices.Litmarket.LitmarketGetter"
    };

    /// <summary>Показывать ли карточку книги до скачивания для этого загрузчика (см. <see cref="NoPreviewGetters"/>).</summary>
    public static bool SupportsPreview(Type getterType) => !NoPreviewGetters.Contains(getterType.FullName ?? string.Empty);

    /// <summary>В Android дополняем книгу только аудио и изображениями, без экспорта исходных книг.</summary>
    internal static void NormalizeAdditionalTypes(Options options)
    {
        var requested = options.AdditionalTypes?.ToArray();
        // У ядра null/пустой список означает все типы. Для старых настроек задаём разрешённые явно.
        options.AdditionalTypes = requested is null or { Length: 0 }
            ? options.Additional ? [AdditionalTypeEnum.Audio, AdditionalTypeEnum.Images] : []
            : requested.Where(type => type is AdditionalTypeEnum.Audio or AdditionalTypeEnum.Images).Distinct().ToArray();
        // После удаления единственного Books пустой список не должен снова включить все типы.
        if (!options.AdditionalTypes.Any()) options.Additional = false;
    }

    /// <summary>Скачивает одну книгу (одну ссылку из options.Url) во все запрошенные форматы.</summary>
    /// <param name="options">Опции ядра; SavePath и TempPath должны указывать на рабочие папки задания.</param>
    /// <param name="logger">Куда писать журнал (строки ядра на русском: «Загружаю главу …»).</param>
    /// <param name="onPreview">
    /// Вызывается, как только известны название/автор/обложка; null — без превью. Может и не вызваться:
    /// превью необязательное (см. <see cref="TryPreviewAsync"/>).
    /// </param>
    /// <param name="ct">Отмена. Ядро токен не принимает, поэтому отмена реализована через закрытие HttpClient.</param>
    /// <exception cref="OperationCanceledException">Если загрузку отменили.</exception>
    public static async Task<BookJobResult> RunAsync(Options options, ILogger logger, Action<BookPreview> onPreview, CancellationToken ct,
        SiteMirrorRoute mirrorRoute = null, bool mirrorSelectionCaptured = false, FullDiagnosticTrace fullTrace = null,
        OperationReport report = null, Action<GetterBase, BookGetterConfig> configureGetter = null, IBookBrowser browser = null)
    {
        report ??= OperationReport.Current ?? new OperationReport();
        using var reportScope = report.Activate();
        NormalizeAdditionalTypes(options);
        Directory.CreateDirectory(options.SavePath);
        Directory.CreateDirectory(options.TempPath);

        var url = options.Url.First().AsUri();
        if (browser != null) mirrorRoute = null;
        else if (!mirrorSelectionCaptured) mirrorRoute ??= GetterResolver.ResolveMirror(url);
        if (mirrorRoute != null)
        {
            url = mirrorRoute.Canonicalize(url);
            options.Url = [url.AbsoluteUri];
            logger.LogInformation("Выбрано зеркало {Mirror} для {Site}; вход {Auth}", mirrorRoute.MirrorOrigin.IdnHost,
                mirrorRoute.CanonicalOrigin.IdnHost, mirrorRoute.TrustCredentials ? "разрешён пользователем" : "отключён");
            if (!mirrorRoute.TrustCredentials)
            {
                options.Login = options.Password = null;
                options.SiteSession = null;
                options.LitnetSessionProvider = null;
            }
        }
        // Проверяем до загрузчика: старая запись или прямой вызов не должны обходить ограничения формы.
        options.Format = FormatSupport.ForDownload(url.AbsoluteUri, options.Format);
        if (FormatSupport.IsComic(url.AbsoluteUri)) options.NoImage = false;

        // Стандартная конфигурация ядра: HttpClient с CookieContainer, распаковкой gzip/brotli,
        // прокси из настроек и таймаутом options.Timeout (ВАЖНО: 0 в Options = ошибка, задаём явно)
        // Только отдельный журнал владельца: обычная сериализация Options намеренно исключает сеанс.
        if (fullTrace != null)
            fullTrace.Write("pipeline-options", System.Text.Json.JsonSerializer.Serialize(new
            {
                Options = options,
                Session = options.SiteSession == null ? null : new { options.SiteSession.Kind, options.SiteSession.Host, options.SiteSession.AccessToken },
                Mirror = mirrorRoute
            }));
        var config = browser == null ? BookGetterConfig.GetDefault(options, logger, mirrorRoute, fullTrace) : null;
        if (config != null)
        {
            config.CancellationToken = ct;
            MangaDownloadLimit.Apply(config, url);
        }

        // Ядро не принимает CancellationToken — обрываем запросы, освобождая HttpClient.
        // Текущий запрос упадёт с исключением, а дальше мы превратим его в OperationCanceledException.
        await using var registration = config == null ? default : ct.Register(() =>
        {
            try
            {
                config.Client.CancelPendingRequests();
                config.Client.Dispose();
            }
            catch
            {
                // уже освобождён
            }
        });

        var stage = "создание загрузчика";
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        void Stage(DownloadStage value, string name = null)
        {
            stage = name ?? DownloadFailure.StageLabel(value);
            report.SetStage(value);
            if (logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("Конвейер: этап={Stage}; прошло={Elapsed} мс; память managed={Memory} байт; отмена={Cancelled}",
                    stage, elapsed.ElapsedMilliseconds, GC.GetTotalMemory(false), ct.IsCancellationRequested);
        }
        try
        {
            if (browser != null)
            {
                Stage(DownloadStage.Preview);
                using var captured = await BrowserBook.ReadAsync(browser, url, options, logger, metadata =>
                {
                    onPreview?.Invoke(metadata);
                    Stage(DownloadStage.Downloading);
                }, ct);
                return await BuildAsync(captured);
            }
            // Внимание: GetterBase.Dispose() освобождает весь config (HttpClient, временную папку)
            using var getter = GetterResolver.Create(config, url);
            configureGetter?.Invoke(getter, config);

            logger.LogDebug("Конвейер: загрузчик={Getter}; вход={Credentials}; предпросмотр={Preview}; кэш глав={ChapterCache}; кэш сеанса={AuthCache}",
                getter.GetType().FullName, config.HasCredentials, onPreview != null && SupportsPreview(getter.GetType()),
                !string.IsNullOrWhiteSpace(options.ChapterCachePath), !string.IsNullOrWhiteSpace(options.AuthCachePath));
            logger.LogInformation($"Подключаюсь к {url.Host}");
            Stage(DownloadStage.Initializing);
            await getter.Init();
            Stage(DownloadStage.Authorization);
            if (options.SiteSession?.Kind == BrowserSiteSession.Kind)
            {
                logger.LogInformation("Использую сохранённый браузерный сеанс сайта.");
                await getter.AuthorizeBrowserSession();
            }
            else await getter.Authorize();
            ct.ThrowIfCancellationRequested();

            if (getter is SinglePassGetterBase singlePass && onPreview != null)
            {
                // Карточка обязательна для самого скачивания. Повторять её при 403/404 или таймауте нельзя.
                Stage(DownloadStage.Preview);
                singlePass.OnPreview = metadata =>
                {
                    try { onPreview(BookPreview.From(metadata)); }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        logger.LogDebug("Не удалось показать карточку книги: {Type}", ex.GetType().Name);
                    }
                    Stage(DownloadStage.Downloading);
                };
            }
            else
            {
                if (onPreview != null && SupportsPreview(getter.GetType()))
                {
                    Stage(DownloadStage.Preview);
                    await TryPreviewAsync(getter, url, options, logger, onPreview, ct);
                }
                Stage(DownloadStage.Downloading);
            }

            // Полная загрузка: главы, картинки (если не выбрано «без картинок»), диапазон глав из options.Start/End
            using var book = await getter.Get(url);
            return await BuildAsync(book);
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is not OperationCanceledException)
        {
            report.Fail(ex, cancelled: true);
            logger.LogDebug("Конвейер отменён на этапе {Stage}; прошло {Elapsed} мс; тип={Type}", stage, elapsed.ElapsedMilliseconds, ex.GetType().FullName);
            // После отмены ядро падает с чем угодно (ObjectDisposedException, HttpRequestException…) —
            // приводим к одному понятному типу
            throw new OperationCanceledException("Скачивание отменено", ex, ct);
        }
        catch (Exception ex)
        {
            report.Fail(ex, ct.IsCancellationRequested);
            logger.LogDebug("Конвейер: ошибка на этапе {Stage}; прошло {Elapsed} мс; отмена={Cancelled}", stage, elapsed.ElapsedMilliseconds, ct.IsCancellationRequested);
            logger.LogDebug("{ExceptionDump}", ex.ToString());
            throw;
        }
        finally
        {
            config?.Dispose();
        }

        async Task<BookJobResult> BuildAsync(Book book)
        {
            ct.ThrowIfCancellationRequested();
            if (book.ContentKind == BookContentKind.Audio)
            {
                // Числовой URL ЛитРес раскрывает тип издания только после получения карточки.
                options.Format = [AudioZipBuilder.Format];
                onPreview?.Invoke(BookPreview.From(book));
            }
            Stage(DownloadStage.Validation);
            if (!options.NoChapters) CheckDownloadedContent(book, logger);
            foreach (var format in options.Format)
            {
                Stage(DownloadStage.Building, "сборка " + format);
                await BuilderProvider.Get(format, options, logger, ct).Build(book);
                ct.ThrowIfCancellationRequested();
            }
            if (options.Additional && book.ContentKind != BookContentKind.Audio)
            {
                Stage(DownloadStage.AdditionalFiles);
                await new AdditionaFileBuilder(options, logger).Build(book);
            }
            var files = Directory.EnumerateFiles(options.SavePath, "*", SearchOption.AllDirectories).ToList();
            Stage(DownloadStage.Completed);
            return new BookJobResult(BookInfo.From(book), options.SavePath, files);
        }
    }

    /// <summary>Возвращённые пустые главы не должны исчезать без предупреждения.</summary>
    internal static void CheckDownloadedContent(Book book, ILogger logger)
    {
        if (book.ContentKind == BookContentKind.Audio)
        {
            AudioFiles.ValidateTracks(book);
            logger.LogInformation("Аудиокнига: получено {Tracks} треков; готовлю архив ZIP", book.AudioTracks.Count);
            return;
        }
        var chapters = book.Chapters.ToList();
        var missing = chapters.Where(c => !c.IsValid && !c.Images.Any()).ToList();
        logger.LogDebug("Книга: глав получено={Total}; пустых без иллюстраций={Missing}; обложка={Cover}", chapters.Count, missing.Count, book.Cover != null);
        if (chapters.Count == missing.Count)
            throw new InvalidOperationException("Не получено ни одной главы. Проверьте доступ к книге, выбранный диапазон и журнал; пустой файл не будет сохранён.");
        foreach (var chapter in missing)
            logger.LogWarning("Не получен текст главы «{Title}». Она не войдёт в книгу; возможно, требуется доступ на сайте.", chapter.Title ?? "без названия");
        if (missing.Count > 0)
            throw new IncompleteBookException($"Не получено глав: {missing.Count} из {chapters.Count}. Неполная книга не будет выдана за успешно скачанную.");
    }

    /// <summary>Обычную ошибку карточки пишем в журнал; HTTP 429 останавливает задание без повторного Get.</summary>
    private static async Task TryPreviewAsync(GetterBase getter, Uri url, Options options, ILogger logger, Action<BookPreview> onPreview, CancellationToken ct)
    {
        // Доп. файлы (иллюстрации, аудио, оригиналы) карточке не нужны, а часть загрузчиков качает их,
        // не глядя на NoChapters (например, галерею author.today) — на время превью выключаем
        var additional = options.Additional;
        options.NoChapters = true;
        options.Additional = false;
        try
        {
            using var shortBook = await getter.GetPreview(url);
            onPreview(BookPreview.From(shortBook));
        }
        catch (Exception ex) when (SiteRateLimitScope.IsRateLimited(ex)) { throw; }
        // Подтверждённое требование входа/возраста не исчезнет при повторе той же карточки.
        catch (SiteAccessException) { throw; }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug("Ошибка необязательной карточки: {ExceptionDump}", ex.ToString());
            logger.LogInformation($"Не удалось получить карточку книги, скачиваю без неё: {ex.Message}");
        }
        finally
        {
            options.NoChapters = false;
            options.Additional = additional;
        }

        ct.ThrowIfCancellationRequested();
    }
}
