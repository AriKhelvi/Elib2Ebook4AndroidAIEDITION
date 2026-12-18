// ============================================================================
// E2E для Android — очередь скачивания: запуск, отмена, журнал, сохранение результата
// ----------------------------------------------------------------------------
// [AI-EDITION] Сгенерировано ИИ (Claude, Anthropic) под присмотром человека. Стабильность не гарантируется — см. android/README.md.
// ============================================================================
//
// Жизненный цикл одного «задания» (нажатие «Скачать», объект Job):
//
//   StartAsync  → спросить разрешения, создать Job, удержать foreground-сервис, уйти в фон (Task.Run)
//   RunAsync    → для каждой ссылки: BookPipeline в личную папку work/<session>/jobs/<guid> → копия в «Загрузки»
//                 (или выбранную папку) → запись в историю → удаление рабочей папки
//   Finish      → отпустить сервис, показать тост и (если приложение свёрнуто) уведомление «Книга готова»
//
// Отмена не ждёт ядро: интерфейс освобождается сразу, а «хвост» задания дорабатывает в фоне вхолостую.
// Он пишет только в свой Job (журнал, файлы, карточка) и видит Job.Cancelled — поэтому до следующего
// задания ему не дотянуться. Запись в хранилище после отмены не начинается, а начатая — прерывается
// (токен отмены) и откатывается; foreground-сервис держится, пока она не закончится (см. HoldService).

using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Misc;

namespace E2E.Droid.Services;

/// <summary>Получение или обновление входа Litnet из защищённого хранилища приложения.</summary>
public interface ILitnetSessionProvider
{
    string AccountId => null;
    Task<BrowserAuthSession> GetAsync(string rejectedToken, CancellationToken cancellationToken);
    Task<ILitnetSessionProvider> CaptureAsync(CancellationToken cancellationToken) => Task.FromResult(this);
    Task<ILitnetSessionProvider> CaptureAccountAsync(string accountId, CancellationToken cancellationToken) => CaptureAsync(cancellationToken);
}

/// <summary>Что скачивать — собирается из формы на главном экране.</summary>
public sealed class DownloadRequest
{
    /// <summary>Одна или несколько ссылок; каждая скачивается отдельно, со своим загрузчиком.</summary>
    public IReadOnlyList<string> Urls { get; init; } = [];

    /// <summary>epub, fb2, cbz, txt — как ключ --format консольной версии.</summary>
    public IReadOnlyList<string> Formats { get; init; } = [];

    /// <summary>
    /// Свой формат для отдельных ссылок — когда в одной пачке и манга (CBZ), и ранобэ (текстовый формат);
    /// ссылкам, которых тут нет, достаётся Formats.
    /// </summary>
    public IReadOnlyDictionary<string, string> FormatByUrl { get; init; }

    public IReadOnlyList<string> FormatsFor(string url)
        => FormatSupport.ForDownload(CanonicalUrl(url),
            FormatByUrl != null && FormatByUrl.TryGetValue(url, out var format) ? [format] : Formats);

    [System.Text.Json.Serialization.JsonIgnore] internal IReadOnlyDictionary<string, SiteMirrorRoute> MirrorByUrl { get; init; }
    internal string CanonicalUrl(string url) => MirrorByUrl != null
        ? (MirrorByUrl.GetValueOrDefault(url)?.Canonicalize(new Uri(url)).AbsoluteUri ?? url)
        : SiteMirrorRegistry.Shared.Canonicalize(new Uri(url)).AbsoluteUri;
    internal string CredentialHostFor(string url) => GetterResolver.CredentialHost(new Uri(CanonicalUrl(url)));
    internal string AccountHostFor(string url) => AccountHostByUrl?.GetValueOrDefault(url) ?? CredentialHostFor(url);

    [System.Text.Json.Serialization.JsonIgnore] public string Login { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string Password { get; init; }
    /// <summary>Ручной вход относится только к этому сайту, а не ко всем ссылкам задания.</summary>
    public string CredentialHost { get; init; }
    public IReadOnlyDictionary<string, string> AccountIdByHost { get; init; }
    /// <summary>Явно сохранённый namespace аккаунта при повторе из истории; не поиск по алиасам.</summary>
    public IReadOnlyDictionary<string, string> AccountHostByUrl { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] internal IReadOnlyDictionary<string, SiteAccount> AccountSnapshots { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] internal ILitnetSessionProvider CapturedLitnet { get; init; }

    /// <summary>«Скачать без картинок» (--no-image). Для CBZ не применяется — там нужны именно картинки.</summary>
    public bool NoImage { get; init; }
    public bool BrowserMode { get; init; }
    public bool BoostyFollowPostLinks { get; init; }
    /// <summary>Версии выбраны явно: аудио скачивается отдельным ZIP, не дублируется в дополнениях текста.</summary>
    public bool SeparateEditions { get; init; }

    internal static bool IsBoostyPost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        uri = SiteMirrorRegistry.Shared.Canonicalize(uri);
        var path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo)
            && (uri.IdnHost == "boosty.to" || uri.IdnHost == "www.boosty.to")
            && path.Length == 3 && path[1] == "posts" && Guid.TryParse(path[2], out _);
    }

    /// <summary>Диапазон глав по номерам (--start/--end); отрицательные числа считаются с конца.</summary>
    public int? Start { get; init; }
    public int? End { get; init; }

    /// <summary>Диапазон глав по названиям (--start-name/--end-name).</summary>
    public string StartName { get; init; }
    public string EndName { get; init; }

    internal static DownloadRequest FromHistory(BookRecord record, string textFormat)
    {
        var formats = record.Formats.Where(FormatSupport.All.Contains).ToList();
        // Старые .org-записи ссылались на .me. Одинаковый id="legacy" может существовать в обоих списках.
        var host = record.AccountHost ?? GetterResolver.SiteHost(new Uri(record.Url));
        return new DownloadRequest
        {
            Urls = [record.Url], Formats = formats.Count > 0 ? formats : [FormatSupport.ForUrl(record.Url, textFormat)],
            NoImage = record.NoImage,
            BrowserMode = record.BrowserMode,
            BoostyFollowPostLinks = record.BoostyFollowPostLinks,
            SeparateEditions = record.SeparateEditions,
            AccountIdByHost = record.AccountId == null ? null : new Dictionary<string, string> { [host] = record.AccountId },
            AccountHostByUrl = record.AccountId == null ? null : new Dictionary<string, string> { [record.Url] = host },
            Start = record.Start, End = record.End, StartName = record.StartName, EndName = record.EndName
        };
    }
}

public enum DownloadState
{
    /// <summary>Ничего не происходит, результатов на экране нет.</summary>
    Idle,
    Running,
    /// <summary>Закончено, хотя бы одна книга сохранена.</summary>
    Done,
    /// <summary>Закончено, ничего не сохранено.</summary>
    Failed,
    Cancelled
}

/// <summary>
/// Очередь скачивания: живёт всё время работы приложения (переход между вкладками её не прерывает),
/// держит foreground-сервис, пока идёт загрузка, и складывает готовые файлы в общую папку.
/// Зарегистрирована в DI как singleton (см. MauiProgram).
/// </summary>
public sealed class DownloadManager(
    AppSettings settings,
    IBookStorage storage,
    IPlatformServices platform,
    HistoryStore history,
    ToastService toasts,
    ILitnetSessionProvider litnetSessions = null,
    CredentialStore credentials = null,
    OwnerDiagnosticsService ownerDiagnostics = null,
    JaomixChallengeService challenges = null,
    IBookBrowser browser = null)
{
    /// <summary>Журнал ограничен, чтобы книга на тысячу глав не съела память.</summary>
    private const int MaxLogLines = 3000;

    internal static string DescribeSavedFiles(IReadOnlyCollection<SavedFile> files)
    {
        var books = files.Count(file => file.IsBook);
        return $"файлов книги: {books}; дополнительных файлов: {files.Count - books}";
    }

    /// <summary>С «Подробным журналом» строк куда больше (каждое TLS-соединение) — и предел выше.</summary>
    private const int MaxDebugLogLines = 20000;

    /// <summary>
    /// Защищает смену задания, State, Job.Cancelled и счётчик удержаний сервиса — всё, что должно
    /// меняться согласованно между UI-потоком (StartAsync, Cancel) и фоновым (RunAsync).
    /// </summary>
    private readonly object _sync = new();

    /// <summary>Текущее (или последнее) задание. Интерфейс читает всё отсюда; пустое — до первого скачивания.</summary>
    private volatile Job _job = new(new DownloadRequest());
    private readonly BoundedFileLog _persistentLog = new(Path.Combine(FileSystem.AppDataDirectory, "logs", "download.log"));
    private readonly BoundedFileLog _structuredLog = new(Path.Combine(FileSystem.AppDataDirectory, "logs", "download-events.jsonl"), 4 * 1024 * 1024);
    public IReadOnlyList<string> StructuredReport => _structuredLog.Read();

    /// <summary>
    /// 1 — StartAsync уже идёт (ждёт разрешений). Защита от двойного старта: между проверкой IsRunning
    /// и State = Running есть await-ы, и второе нажатие успело бы проскочить проверку.
    /// </summary>
    private int _starting;

    /// <summary>Диагностика резервирует сеть до системных диалогов и до завершения фоновой работы.</summary>
    private bool _diagnosticActive;

    /// <summary>Включает отменённые задания, пока они фактически не освободили сетевые ресурсы.</summary>
    private int _activeWorkers;

    /// <summary>
    /// Сколько причин держать foreground-сервис: идущее задание (одна, см. Job.HoldsService) плюс каждая
    /// идущая запись в хранилище (см. WriteResultAsync). Меняется только под _sync.
    /// </summary>
    private int _serviceHolds;
    private readonly HashSet<ServiceHold> _foregroundOperations = [];

    /// <summary>1 — обновление интерфейса уже запланировано (см. NotifyChanged).</summary>
    private int _changePending;

    /// <summary>Когда последний раз обновляли текст в шторке. Только под _sync.</summary>
    private DateTime _lastNotificationUpdate;

    /// <summary>Интерфейс подписывается и перерисовывается. Может вызываться из фонового потока!</summary>
    public event Action Changed;

    public DownloadState State { get; private set; }

    public bool IsRunning => State == DownloadState.Running;

    /// <summary>Включает ожидание системных разрешений и резервирование сети диагностикой.</summary>
    public bool IsBusy => IsRunning || Volatile.Read(ref _starting) != 0 || Volatile.Read(ref _diagnosticActive);

    /// <summary>Последняя строка журнала — показывается в блоке прогресса, как на кнопке веб-версии.</summary>
    public string Status => _job.Status;

    /// <summary>Карточка книги (название, автор, обложка) — появляется до того, как скачаются главы.</summary>
    public BookPreview Preview => _job.Preview;

    /// <summary>Адрес миниатюры обложки карточки (/_covers/…, см. CoverThumbnails); null — обложки нет.</summary>
    public string PreviewCoverUrl => _job.PreviewCoverUrl;

    /// <summary>Номер текущей ссылки (с 1) при скачивании нескольких книг.</summary>
    public int Current => _job.Current;

    /// <summary>
    /// Сколько глав текущей книги уже загружено — по строкам журнала «Загружаю главу …» (GetterBase ядра).
    /// Общего числа глав ядро не сообщает, поэтому полоса прогресса бегущая, а рядом — этот счётчик.
    /// </summary>
    public int ChaptersLoaded => Volatile.Read(ref _job.Chapters);
    public int AudioTracksLoaded => Volatile.Read(ref _job.AudioTracks);

    public int Total => _job.Request.Urls.Count;

    // Коллекции читаются из UI-потока, а пишутся из фонового — поэтому отдаём копии под lock

    public IReadOnlyList<string> Log => _job.Log.Count > 0 ? Copy(_job.Log) : _persistentLog.Read();

    public IReadOnlyList<string> Warnings => Copy(_job.Warnings);
    public int WarningCount => Volatile.Read(ref _job.WarningCount);

    /// <summary>Файлы, сохранённые в текущем/последнем задании (книги, обложки, доп. файлы).</summary>
    public IReadOnlyList<SavedFile> Saved => Copy(_job.Saved);

    /// <summary>Короткие сообщения об ошибках по каждой не скачавшейся ссылке.</summary>
    public IReadOnlyList<string> Errors => Copy(_job.Errors);

    /// <summary>Отдельная иллюстрация для превышения лимита манги в текущем задании.</summary>
    public bool MangaLimitExceeded => _job.MangaLimitExceeded;

    /// <summary>
    /// Запускает задание. Вызывать из UI-потока (запрос разрешения показывает системный диалог).
    /// Повторный вызов, пока идёт запуск или скачивание, ничего не делает.
    /// </summary>
    /// <returns>true — задание запущено; false — уже идёт другое, нет ссылок или нет доступа к памяти.</returns>
    public async Task<bool> StartAsync(DownloadRequest request)
    {
        if (request.Urls.Count == 0 || IsRunning)
        {
            return false;
        }

        if (request.BrowserMode && (browser == null || request.Urls.Count != 1 ||
            !BrowserBook.TryAddress(request.Urls[0], out _)))
        {
            toasts.Show("Нужна одна HTTPS-ссылка на страницу текстовой книги с оглавлением.", ToastKind.Error, 8);
            return false;
        }
        if (!request.BrowserMode && request.Urls.Any(BookSeriesService.IsSeriesUrl))
        {
            toasts.Show("Это ссылка на серию. Сначала выберите книги на главном экране.", ToastKind.Error, 8);
            return false;
        }

        // Атомарно занимаем запуск: двойное нажатие «Скачать» (или «Скачать заново» + авто-старт по ссылке
        // из «Поделиться») иначе запустило бы два задания, пока первое ждёт разрешений
        if (Interlocked.CompareExchange(ref _starting, 1, 0) != 0)
        {
            return false;
        }

        try
        {
            bool diagnosticActive;
            lock (_sync) diagnosticActive = _diagnosticActive;
            if (diagnosticActive)
            {
                toasts.Show("Сейчас идёт диагностика — дождитесь окончания или остановите её в настройках");
                return false;
            }
            // Пока запуск занят, Running может выставить только этот вызов — но проверяем ещё раз
            // на случай, если предыдущий запуск закончился между первой проверкой и CompareExchange
            if (IsRunning)
            {
                return false;
            }

            // Android 7–9: без разрешения на запись книгу некуда сохранить — не начинаем зря
            try
            {
                if (!await storage.EnsureWriteAccessAsync())
                {
                    toasts.Show("Без доступа к памяти книги некуда сохранить. Разрешите доступ или выберите папку в настройках", ToastKind.Error, 8);
                    return false;
                }
            }
            catch (InvalidOperationException ex)
            {
                toasts.Show(LogText.Clean(ex.Message), ToastKind.Error, 10);
                return false;
            }

            // Android 13+: без разрешения не будет видно прогресса в шторке (сама загрузка всё равно пойдёт)
            await platform.RequestNotificationPermissionAsync();

            // Встроенный браузер сам показывает страницу. Не подключаем входы и зеркала загрузчиков.
            try { if (!request.BrowserMode) request = await CaptureAccountsAsync(request); }
            catch (Exception error)
            {
                toasts.Show(LogText.Clean(error is LitnetAuthStorageException ? error.Message :
                    "Не удалось выбрать сохранённый аккаунт. Проверьте вход во вкладке «Сайты»."), ToastKind.Error, 8);
                return false;
            }
            var fullTrace = ownerDiagnostics?.Capture;
            var job = new Job(request) { Debug = settings.DebugLog || fullTrace != null, FullTrace = fullTrace };
            lock (_sync)
            {
                _job = job;
                _persistentLog.Reset();
                _structuredLog.Reset();
                _persistentLog.Append($"# Запуск скачивания {DateTimeOffset.Now:O}; E2E {platform.AppVersion} ({BuildInfo.Kind(platform.AppVersion)}), сборка {platform.BuildNumber}, коммит {BuildInfo.Commit}");
                State = DownloadState.Running;
                job.HoldsService = true;
                HoldService(job.Status);
                // Сохраняем foreground и после Finish/Cancel, пока приватный отчёт копируется в папку журналов.
                if (job.FullTrace != null) job.FullLogHold = KeepServiceAlive(job.Status);
                Interlocked.Increment(ref _activeWorkers);
            }

            Changed?.Invoke();
            _ = Task.Run(async () =>
            {
                try { await RunAsync(job); }
                finally { Interlocked.Decrement(ref _activeWorkers); }
            });
            return true;
        }
        finally
        {
            // Освобождаем запуск только после State = Running: следующий вызов увидит IsRunning
            Volatile.Write(ref _starting, 0);
        }
    }

    /// <summary>Отмена: интерфейс освобождается сразу, ядро дорабатывает «вхолостую» в фоне.</summary>
    public void Cancel()
    {
        Job job;
        lock (_sync)
        {
            if (!IsRunning)
            {
                return;
            }

            job = _job;
            // До Cts.Cancel(): к моменту, когда хвост задания увидит отмену, флаг уже стоит,
            // и все его записи в журнал, шторку и историю отбрасываются
            job.Cancelled = true;
            job.Status = "Отменено";
            State = DownloadState.Cancelled;
            ReleaseJobHold(job);

            // Сервис ещё держит начатая запись в хранилище: она прервётся и откатится, тогда он и остановится
            if (_serviceHolds > 0)
            {
                platform.UpdateBackgroundWork("Отменяю: прерываю сохранение…");
            }
        }

        AppendLog(job, "Скачивание отменено");

        // Ядро может ещё несколько секунд дожидаться повторов запросов — не ждём его,
        // а отпускаем задание доработать в фоне; его результаты будут проигнорированы
        job.Cts.Cancel();
        Changed?.Invoke();
    }

    /// <summary>
    /// Держать foreground-сервис, пока не освободят результат (Dispose), — для долгой работы не из очереди
    /// (диагностика в Настройках → Отладка). Считается вместе с удержаниями заданий, поэтому не мешает скачиванию.
    /// </summary>
    public IDisposable KeepServiceAlive(string text, Action cancel = null)
    {
        lock (_sync)
        {
            HoldService(text);
            var hold = new ServiceHold(this, cancel);
            if (cancel != null) _foregroundOperations.Add(hold);
            return hold;
        }
    }

    /// <summary>Общая кнопка уведомления и системный таймаут отменяют именно активную фоновую операцию.</summary>
    public void CancelForegroundOperations()
    {
        ServiceHold[] operations;
        lock (_sync) operations = _foregroundOperations.ToArray();
        CancelSafely(Cancel);
        foreach (var operation in operations) CancelSafely(operation.Cancel);
    }

    private void CancelSafely(Action cancel)
    {
        try { cancel(); }
        catch (ObjectDisposedException) { /* Операция уже завершилась. */ }
        catch (Exception error)
        {
            // Ошибка чужого обработчика токена не должна мешать отмене остальных операций
            // и немедленной остановке сервиса при системном таймауте.
            _persistentLog.Append($"Не удалось завершить обработчик отмены фоновой операции: {error.GetType().Name}");
        }
    }

    /// <summary>Взаимно исключает диагностику и скачивание, в том числе пока ожидаются системные разрешения.</summary>
    public bool TryReserveDiagnostics(out IDisposable lease)
    {
        lock (_sync)
        {
            lease = null;
            if (IsBusy || Volatile.Read(ref _activeWorkers) != 0) return false;
            _diagnosticActive = true;
            lease = new DiagnosticReservation(this);
            return true;
        }
    }

    private sealed class DiagnosticReservation(DownloadManager owner) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            lock (owner._sync) owner._diagnosticActive = false;
        }
    }

    private sealed class ServiceHold(DownloadManager owner, Action cancel) : IDisposable
    {
        private int _released;
        private Action _cancel = cancel;

        public void Cancel()
        {
            var callback = Interlocked.Exchange(ref _cancel, null);
            callback?.Invoke();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                lock (owner._sync)
                {
                    Interlocked.Exchange(ref _cancel, null);
                    owner._foregroundOperations.Remove(this);
                    owner.ReleaseService();
                }
            }
        }
    }

    /// <summary>Убирает результаты прошлого скачивания с главного экрана.</summary>
    public void Dismiss()
    {
        lock (_sync)
        {
            if (IsRunning)
            {
                return;
            }

            State = DownloadState.Idle;
        }

        Changed?.Invoke();
    }

    /// <summary>Резервирует паузу между заданиями для общей очистки журналов.</summary>
    internal bool TryClearLogs(Action clearOtherLogs)
    {
        if (Interlocked.CompareExchange(ref _starting, 1, 0) != 0) return false;
        try
        {
            lock (_sync)
            {
                if (IsRunning || _diagnosticActive) return false;
                // Отменённое ядро может ещё выдать запоздалую строку: она не должна вернуть очищенный лог.
                _job.LogCleared = true;
                lock (_job.Log)
                {
                    _job.Log.Clear();
                    _job.LogCharacters = 0;
                }
                _persistentLog.Delete();
                _structuredLog.Delete();
                clearOtherLogs();
                return true;
            }
        }
        finally
        {
            Volatile.Write(ref _starting, 0);
            Changed?.Invoke();
        }
    }

    /// <summary>Фоновая часть задания. Что бы ни случилось, заканчивается Finish — «вечного» скачивания не будет.</summary>
    private async Task RunAsync(Job job)
    {
        using var reportHold = job.FullLogHold ?? (ownerDiagnostics != null && job.FullTrace != null
            ? KeepServiceAlive(job.Status) : null);
        try { await RunCapturedAsync(job); }
        finally
        {
            if (ownerDiagnostics != null && job.FullTrace != null)
            {
                await ownerDiagnostics.AutoSaveAsync(job.FullTrace,
                    new[] { $"# Журнал скачивания; E2E {platform.AppVersion}; {DateTimeOffset.Now:O}",
                        $"# Итог: отменено={job.Cancelled}; ошибок={job.Errors.Count}; предупреждений={job.WarningCount}" }
                    .Concat(Copy(job.Log)));
            }
        }
    }

    private async Task RunCapturedAsync(Job job)
    {
        job.FullTrace?.Write("download-start", $"E2E {platform.AppVersion}; build={platform.BuildNumber}; commit={BuildInfo.Commit}; urls={string.Join("\n", job.Request.Urls)}");
        using var network = job.Debug ? new NetworkDiagnostics(platform, line => DebugLine(job, line),
            job.FullTrace == null ? null : line => job.FullTrace.Write("network", line)) : null;
        // «Подробный журнал»: каждая проверка сертификата — строкой в журнал этого задания
        Action<string> tlsTrace = line => DebugLine(job, "TLS " + line);
        if (job.Debug)
        {
            CertificatePolicy.Traced += tlsTrace;
            DebugLine(job, $"E2E {platform.AppVersion} (сборка {platform.BuildNumber}), ядро {BuildInfo.CoreVersion}, коммит {BuildInfo.Commit}");
            foreach (var (key, value) in platform.DescribeDevice())
            {
                DebugLine(job, $"{key}: {value}");
            }

            foreach (var line in DiagnosticsRunner.DescribeSettings(settings, storage))
            {
                DebugLine(job, line);
            }
        }

        try
        {
            await DownloadAllAsync(job);
        }
        catch (Exception ex)
        {
            // Ошибки отдельных книг ловятся в DownloadAllAsync; сюда попадает только непредвиденное
            if (!job.Cancelled)
            {
                lock (job.Errors) job.Errors.Add(LogText.Clean(ex.Message));
                WriteException(job, $"Непредвиденная ошибка: {ex.Message}", ex);
            }
        }
        finally
        {
            CertificatePolicy.Traced -= tlsTrace;
            Finish(job);
            job.FullTrace?.Write("download-finish", $"cancelled={job.Cancelled}; errors={job.Errors.Count}; warnings={job.WarningCount}");
        }
    }

    /// <summary>По очереди скачивает все ссылки задания.</summary>
    private async Task DownloadAllAsync(Job job)
    {
        var request = job.Request;
        var ct = job.Cts.Token;
        var rateLimits = new SiteRateLimitScope();

        // Рабочие папки — в личных данных: очистка Android-кэша не должна оборвать сборку книги.
        // После каждой книги удаляем её папку; остатки предыдущих сессий убираются при запуске.
        var jobsRoot = TemporaryWorkspace.JobsDirectory;

        lock (_sync)
        {
            // Task.Run отменённого задания может начаться уже после следующего запуска.
            // Проверка и очистка вместе защищены от смены _job в StartAsync:
            // старое задание не удалит миниатюры новой карточки между проверкой и удалением.
            if (job.Cancelled || !ReferenceEquals(job, _job))
            {
                return;
            }

            TryDelete(CoverThumbnails.PreviewsDir);
        }

        for (var i = 0; i < request.Urls.Count && !job.Cancelled; i++)
        {
            var url = request.Urls[i];
            var workDir = Path.Combine(jobsRoot, Guid.NewGuid().ToString("N"));
            job.Current = i + 1;
            SetPreview(job, null);
            Interlocked.Exchange(ref job.Chapters, 0);
            Interlocked.Exchange(ref job.AudioTracks, 0);

            // Карточка именно этой книги — для записи о неудаче (в job.Preview её может сменить следующая)
            BookPreview preview = null;
            var report = new OperationReport();
            using var reportScope = report.Activate();

            try
            {
                if (rateLimits.TryGetReason(request.CanonicalUrl(url), out var reason))
                {
                    lock (job.Errors) job.Errors.Add(LogText.Clean($"{url}: {reason}"));
                    Write(job, $"{url}: {reason}");
                    await WriteResultAsync(job, () =>
                    {
                        var skipped = NewRecord(url, request);
                        skipped.Error = reason;
                        history.Add(skipped);
                        return Task.CompletedTask;
                    });
                    continue;
                }
                Write(job, $"Начинаю генерацию книги {url}");
                var options = BuildOptions(request, url, workDir);
                var logger = new CallbackLogger(line => Write(job, line), line =>
                {
                    Interlocked.Increment(ref job.WarningCount);
                    lock (job.Warnings)
                    {
                        if (job.Warnings.Count < 50) job.Warnings.Add(LogText.Clean($"{url}: {line}"));
                    }
                }, debug: job.Debug ? line => DebugLine(job, line) : null, fullTrace: job.FullTrace);
                if (options.ChapterCachePath == Path.Combine(FileSystem.AppDataDirectory, "chapter-cache"))
                    await ChapterTextCache.MigrateAsync(Path.Combine(FileSystem.CacheDirectory, "chapter-cache"),
                        options.ChapterCachePath, logger, ct);
                DebugLine(job, $"Параметры ядра: формат {string.Join(",", options.Format)}, главы {options.Start?.ToString() ?? "-"}..{options.End?.ToString() ?? "-"}" +
                               $" ({options.StartName ?? "-"}..{options.EndName ?? "-"}), упрощённый EPUB {options.SimpleEpub}, без картинок {options.NoImage}, обложка {options.Cover}, " +
                               $"доп. файлы {options.Additional} [{string.Join(",", options.AdditionalTypes ?? [])}], связанные посты Boosty {options.BoostyFollowPostLinks}, таймаут {options.Timeout} с, " +
                               $"режим задержки {options.DelayMode}, своя задержка {options.CustomDelaySeconds} с, прокси {DiagnosticsRunner.MaskProxy(options.Proxy)}, логин {(options.Login != null ? "задан" : "нет")}");
                DebugLine(job, $"Способ входа: {(options.LitnetSessionProvider != null ? "браузер Litnet" : options.SiteSession?.Kind ?? (options.Login != null ? "логин и пароль" : "без входа"))}; " +
                    $"аккаунт зафиксирован на старте: {request.AccountSnapshots?.ContainsKey(request.AccountHostFor(url)) == true}");
                var stage = System.Diagnostics.Stopwatch.StartNew();

                var result = await BookPipeline.RunAsync(options, logger, p =>
                {
                    preview = p;
                    if (!job.Cancelled)
                    {
                        DebugLine(job, $"Карточка через {stage.ElapsedMilliseconds} мс: «{p.Title}» / {p.Author}, серия «{p.Seria}», " +
                                       $"обложка {(p.Cover == null ? "нет" : $"{p.Cover.Length} байт {p.CoverMime}")}");
                        SetPreview(job, p);
                        NotifyChanged();
                    }
                }, ct, request.MirrorByUrl?.GetValueOrDefault(url), mirrorSelectionCaptured: request.MirrorByUrl != null,
                    fullTrace: job.FullTrace, report: report, configureGetter: challenges == null ? null : challenges.ConfigureGetter,
                    browser: request.BrowserMode ? browser : null);

                // Отменили, пока ядро работало: сохранять уже нечего
                ct.ThrowIfCancellationRequested();
                DebugLine(job, $"Ядро закончило за {stage.ElapsedMilliseconds} мс: глав {result.Info.Chapters}, аудиотреков {result.Info.AudioTracks}, последняя «{result.Info.LastChapter}», " +
                               $"файлов {result.Files.Count}: {string.Join("; ", result.Files.Select(f => $"{Path.GetRelativePath(result.OutputDir, f)} {new FileInfo(f).Length} байт"))}");
                stage.Restart();

                Write(job, $"Сохраняю в {storage.DestinationLabel}");
                report.SetStage(DownloadStage.Saving);
                await WriteResultAsync(job, async () =>
                {
                    // Копируем всё, что собрало ядро (книги, обложку, доп. файлы), в общую папку.
                    // Отмена посреди копирования откатывает файлы этой книги (см. IBookStorage.SaveTreeAsync)
                    var saved = await storage.SaveTreeAsync(result.OutputDir, f =>
                    {
                        f.BookTitle = result.Title;
                        f.Author = result.Author;
                        f.SourceUrl = url;
                        return f;
                    }, ct, new StorageProgressReporter(p =>
                    {
                        lock (_sync)
                        {
                            if (job.Cancelled || !ReferenceEquals(job, _job)) return;
                            job.Status = $"Сохраняю: {p.CompletedFiles}/{p.TotalFiles} файлов, {p.CopiedBytes / 1024}/{p.TotalBytes / 1024} КБ";
                        }
                        NotifyChanged();
                    }));

                    if (saved.Count == 0)
                    {
                        throw new InvalidOperationException("Ядро не создало ни одного файла");
                    }

                    var handedToHistory = false;
                    try
                    {
                        // Файлы уже в папке — запись о них нужна, даже если отмену нажали в последний миг:
                        // иначе книга осталась бы в «Загрузках», но пропала из вкладки «Книги»
                        var record = NewRecord(url, request);
                        record.OperationId = report.OperationId;
                        record.Files = saved.Where(f => string.IsNullOrEmpty(f.Folder)).ToList();
                        FillRecord(record, result.Info);
                        handedToHistory = true;
                        history.Add(record);
                        lock (job.Saved) job.Saved.AddRange(saved);
                        DebugLine(job, $"Сохранено за {stage.ElapsedMilliseconds} мс: {string.Join("; ", saved.Select(f => $"{f.Folder}/{f.Name} {f.Size} байт {f.Mime} → {f.Uri}"))}");
                        Write(job, $"Готово: {result.Title} ({DescribeSavedFiles(saved)})");
                        report.SetStage(DownloadStage.Completed);
                    }
                    finally
                    {
                        // Ошибка подготовки записи не должна оставлять файлы без истории.
                        // После передачи в Add удалять их нельзя: Changed может упасть уже после сохранения.
                        if (!handedToHistory)
                        {
                            foreach (var file in saved) storage.Delete(file);
                        }
                    }
                });
            }
            catch (OperationCanceledException) when (job.Cancelled)
            {
                report.Fail(new OperationCanceledException(), cancelled: true);
                return;
            }
            catch (Exception ex) when (ex is Elib2Ebook.ExternalServices.Jaomix.JaomixCaptchaCancelledException or BrowserBookCancelledException)
            {
                report.Fail(ex, cancelled: true);
                Cancel();
                return;
            }
            catch (Exception ex)
            {
                if (job.Cancelled)
                {
                    return; // после отмены ядро падает с чем угодно — это не ошибка книги
                }

                if (job.Debug)
                    NetworkDiagnostics.WriteSnapshot(platform, line => DebugLine(job, line), "ошибка скачивания");
                // Другие сайты продолжаются, но после 429 новые книги того же сайта не запрашиваем.
                    rateLimits.Record(request.CanonicalUrl(url), ex);
                // TaskCanceledException без отмены = сработал таймаут HttpClient;
                // AuthenticationException внутри = сертификат сайта не прошёл проверку (см. CertificatePolicy).
                var message = ex is TaskCanceledException
                    ? "Сервер не успевает ответить. Попробуйте увеличить таймаут в настройках"
                    : HasInner<System.Security.Authentication.AuthenticationException>(ex)
                        ? $"Сертификат сайта не прошёл проверку ({CertificatePolicy.LastRejection ?? "причина неизвестна"}). " +
                          "Если сеть надёжная, проверку можно выключить: «Настройки» → «Сеть»"
                        : ex.Message;
                message = LogText.Clean(message);
                var failure = report.Fail(ex);
                message = failure.UserSummary + " " + message;
                if (ex is MangaChapterLimitException) job.MangaLimitExceeded = true;
                lock (job.Errors) job.Errors.Add(LogText.Clean($"{url}: {message}"));
                // В журнал — полный текст исключения со стеком: пригодится для отчёта об ошибке
                WriteException(job, $"Генерация книги {url} завершилась с ошибкой. {message}", ex);

                // Неудачная загрузка тоже попадает в «Книги» — с пометкой и кнопкой «Скачать заново»
                await WriteResultAsync(job, () =>
                {
                    var failed = NewRecord(url, request);
                    failed.Error = message;
                    failed.OperationId = report.OperationId;
                    failed.Failure = failure;
                    FillRecord(failed, preview);
                    history.Add(failed);
                    return Task.CompletedTask;
                });
            }
            finally
            {
                job.FullTrace?.Write("structured-report", string.Join(Environment.NewLine, report.ExportLines()));
                lock (_sync)
                    if (ReferenceEquals(job, _job) && !job.LogCleared)
                        foreach (var line in report.ExportLines()) _structuredLog.Append(line);
                TryDelete(workDir);
            }
        }
    }

    /// <summary>
    /// Карточка книги для интерфейса: обложка уменьшается в файл-миниатюру в кэше и показывается по адресу
    /// (CoverThumbnails), а не data:-URL. Миниатюра прошлой карточки этого задания больше не нужна — удаляется.
    /// </summary>
    private void SetPreview(Job job, BookPreview preview)
    {
        var thumbnail = preview?.Cover == null ? null : platform.SaveThumbnail(preview.Cover, CoverThumbnails.NewPreviewPath());
        var old = job.PreviewCoverPath;

        // Сначала адрес, потом карточка: интерфейс, увидевший новую карточку, увидит и её обложку
        job.PreviewCoverPath = thumbnail;
        job.PreviewCoverUrl = CoverThumbnails.UrlFor(thumbnail);
        job.Preview = preview;

        if (old != null)
        {
            TryDeleteFile(old);
        }
    }

    /// <summary>
    /// Запись результата (файлы, история, миниатюра обложки). Не начинается, если задание уже отменено,
    /// а начатая держит foreground-сервис до своего конца — даже если отмену нажмут посреди записи:
    /// иначе Android мог бы убить свёрнутое приложение на середине файла.
    /// </summary>
    /// <returns>false — задание отменено, ничего не записано.</returns>
    private async Task<bool> WriteResultAsync(Job job, Func<Task> write)
    {
        lock (_sync)
        {
            if (job.Cancelled)
            {
                return false;
            }

            // Задание не отменено — значит, его удержание ещё действует и сервис уже запущен: просто считаем
            _serviceHolds++;
        }

        try
        {
            await write();
            return true;
        }
        finally
        {
            lock (_sync)
            {
                ReleaseService();
            }
        }
    }

    /// <summary>Итог задания: статус, тост, уведомление. Для отменённого — только отпускает сервис.</summary>
    private void Finish(Job job)
    {
        var saved = Copy(job.Saved);
        var errors = Copy(job.Errors);

        lock (_sync)
        {
            ReleaseJobHold(job);
            // Отменённое задание итогов не подводит: интерфейс уже показывает «Отменено» (или следующее задание)
            if (job.Cancelled)
            {
                return;
            }

            State = saved.Count > 0 ? DownloadState.Done : DownloadState.Failed;
            job.Status = errors.Count > 0 ? "Завершено с ошибками" : job.WarningCount > 0 ? "Сохранено с предупреждениями" : "Готово";
        }

        Changed?.Invoke();

        var books = saved.Where(f => f.IsBook).ToList();
        var title = books.FirstOrDefault()?.BookTitle ?? job.Preview?.Title;
        var total = job.Request.Urls.Count;

        string text;
        if (errors.Count == 0 && job.WarningCount > 0)
        {
            text = $"Сохранено с предупреждениями: {job.WarningCount}. Подробности — в журнале";
            toasts.Show(text, ToastKind.Info, 10);
        }
        else if (errors.Count == 0)
        {
            text = total > 1 ? $"Готово книг: {total}" : $"Книга «{title}» сохранена";
            toasts.Show(text, ToastKind.Success);
        }
        else
        {
            text = saved.Count > 0 ? $"Часть книг не скачалась: {errors.Count} из {total}" : errors[0];
            toasts.Show(text, ToastKind.Error, 10);
        }

        // Если приложение на экране, хватает тоста; если свёрнуто — напоминаем уведомлением
        if (!platform.IsInForeground)
        {
            platform.NotifyFinished(job.Status, text);
        }
        AppendLog(job, text);
    }

    /// <summary>
    /// Ещё одна причина держать foreground-сервис (он не даёт Android убить процесс, пока приложение свёрнуто).
    /// Первая запускает сервис, остальные только обновляют текст в шторке. Вызывать под _sync.
    /// </summary>
    private void HoldService(string text)
    {
        if (_serviceHolds++ == 0)
        {
            platform.StartBackgroundWork(text);
        }
        else
        {
            platform.UpdateBackgroundWork(text);
        }
    }

    /// <summary>Последняя причина ушла — останавливаем сервис. Вызывать под _sync.</summary>
    private void ReleaseService()
    {
        if (--_serviceHolds == 0)
        {
            platform.StopBackgroundWork();
        }
    }

    /// <summary>Снимает удержание сервиса самим заданием (в Cancel или Finish — что раньше). Вызывать под _sync.</summary>
    private void ReleaseJobHold(Job job)
    {
        if (job.HoldsService)
        {
            job.HoldsService = false;
            ReleaseService();
        }
    }

    /// <summary>
    /// Опции ядра для одной ссылки — аналог разбора командной строки в Elib2EbookCli.
    /// ВАЖНО: у new Options() таймаут равен 0 (120 подставляет только парсер CLI), поэтому всё задаём явно.
    /// </summary>
    private Options BuildOptions(DownloadRequest request, string url, string workDir)
    {
        var host = request.CredentialHostFor(url);
        var accountHost = request.AccountHostFor(url);
        var mirror = request.MirrorByUrl?.GetValueOrDefault(url);
        var selected = request.AccountSnapshots?.GetValueOrDefault(accountHost);
        var provider = request.AccountSnapshots != null ? request.CapturedLitnet : litnetSessions;
        var browserLogin = !request.BrowserMode && host == "litnet.com" && provider != null && mirror?.TrustCredentials != false
            && selected?.Credential.Session?.Kind != BrowserSiteSession.Kind;
        var manualHost = request.CredentialHost ?? (request.Urls.Count > 0 ? request.CredentialHostFor(request.Urls[0]) : null);
        var manual = host == manualHost && !string.IsNullOrWhiteSpace(request.Login) && !string.IsNullOrWhiteSpace(request.Password);
        var credential = manual ? new SiteCredential(request.Login, request.Password) : selected?.Credential;
        if (mirror?.TrustCredentials == false) credential = null;
        // Разделяем кэш даже при одинаковом адресе книги: права разных аккаунтов не смешиваются.
        var accountKey = credential == null ? null : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(accountHost + "\n" + (selected?.Id ?? credential.Login ?? credential.Session?.Kind))));
        var additionalTypes = settings.AdditionalTypes
            .Select(t => Enum.TryParse<AdditionalTypeEnum>(t, true, out var type) ? (AdditionalTypeEnum?)type : null)
            .Where(t => t.HasValue)
            .Select(t => t!.Value)
            .ToList();
        var separateEditions = request.SeparateEditions && BookEditionService.CanLookup(request.CanonicalUrl(url));
        if (separateEditions) additionalTypes.RemoveAll(type => type == AdditionalTypeEnum.Audio);

        var formats = request.FormatsFor(url);
        var options = new Options
        {
            Url = [request.BrowserMode ? url : request.CanonicalUrl(url)],
            Format = formats,
            SimpleEpub = formats.Contains("epub") && settings.SimpleEpub,
            Login = browserLogin ? null : NullIfEmpty(credential?.Login),
            Password = browserLogin ? null : credential?.Password,
            SiteSession = browserLogin || credential?.Session == null ? null :
                new SiteAuthSession(credential.Session.Kind, credential.Session.AccessToken, accountHost),
            LitnetSessionProvider = browserLogin ? provider.GetAsync : null,
            Proxy = NullIfEmpty(settings.Proxy),
            Timeout = settings.Timeout,
            HeadersTimeoutSeconds = settings.HeadersTimeoutSeconds,
            ReadIdleTimeoutSeconds = settings.ReadIdleTimeoutSeconds,
            Delay = settings.Delay,
            DelayMode = settings.DelayMode,
            CustomDelaySeconds = settings.CustomDelaySeconds,
            NoImage = request.NoImage && !formats.Contains("cbz"),
            BoostyFollowPostLinks = request.BoostyFollowPostLinks && IsBoostyPostUrl(request, url),
            Start = request.Start,
            End = request.End,
            StartName = NullIfEmpty(request.StartName),
            EndName = NullIfEmpty(request.EndName),
            Cover = !request.BrowserMode && settings.Cover,
            Additional = !request.BrowserMode && settings.Additional && (!separateEditions || additionalTypes.Count > 0),
            AdditionalTypes = additionalTypes,
            BookNamePattern = settings.BookNamePattern,
            ChapterCachePath = Path.Combine(FileSystem.AppDataDirectory, "chapter-cache", accountKey ?? string.Empty),
            AuthCachePath = Path.Combine(FileSystem.AppDataDirectory, "auth-cache", accountKey ?? string.Empty),
            SavePath = Path.Combine(workDir, "out"), // сюда билдеры пишут готовые файлы
            TempPath = Path.Combine(workDir, "tmp")  // сюда ядро складывает скачанные картинки
        };
        BookPipeline.NormalizeAdditionalTypes(options);
        return options;
    }

    internal async Task<DownloadRequest> CaptureAccountsAsync(DownloadRequest request)
    {
        var mirrors = request.Urls.Distinct(StringComparer.Ordinal)
            .ToDictionary(url => url, url => GetterResolver.ResolveMirror(new Uri(url)));
        string Host(string url) => GetterResolver.CredentialHost(mirrors[url]?.Canonicalize(new Uri(url)) ?? new Uri(url));
        var accountHosts = request.Urls.Distinct(StringComparer.Ordinal).ToDictionary(url => url,
            url => request.AccountHostByUrl?.GetValueOrDefault(url) ?? Host(url), StringComparer.Ordinal);
        foreach (var (url, accountHost) in accountHosts)
        {
            var targetHost = Host(url);
            if (accountHost == targetHost) continue;
            // Только явный старый повтор для двух официальных доменов MangaLib. Cookies не переносятся.
            if (!((accountHost is "mangalib.me" or "mangalib.org") && (targetHost is "mangalib.me" or "mangalib.org"))
                || request.AccountIdByHost?.GetValueOrDefault(accountHost) == null)
                throw new InvalidOperationException("Сохранённый аккаунт относится к другому сайту. Выберите вход заново.");
        }
        var accounts = new Dictionary<string, SiteAccount>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in accountHosts.Values.Distinct(StringComparer.Ordinal))
        {
            var requestedId = request.AccountIdByHost?.GetValueOrDefault(host);
            var account = credentials == null ? null : requestedId == null
                ? await credentials.GetActiveAccountAsync(host)
                : await credentials.GetAccountAsync(host, requestedId);
            if (requestedId != null && account == null)
                throw new InvalidOperationException("Сохранённый аккаунт удалён. Выберите аккаунт во вкладке «Сайты» и запустите скачивание заново.");
            if (account != null) accounts[host] = account;
        }
        foreach (var (url, accountHost) in accountHosts)
            if (accountHost != Host(url) && accounts.GetValueOrDefault(accountHost)?.Credential.Session is { Kind: not "libsocial" })
                throw new InvalidOperationException("Браузерный сеанс привязан к другому домену. Войдите на выбранном сайте заново.");
        ILitnetSessionProvider captured = null;
        if (litnetSessions != null && accounts.GetValueOrDefault("litnet.com")?.Credential.Session?.Kind != BrowserSiteSession.Kind
            && request.Urls.Any(url => Host(url) == "litnet.com" && mirrors[url]?.TrustCredentials != false))
        {
            var id = request.AccountIdByHost?.GetValueOrDefault("litnet.com") ?? accounts.GetValueOrDefault("litnet.com")?.Id;
            captured = id == null ? await litnetSessions.CaptureAsync(CancellationToken.None)
                : await litnetSessions.CaptureAccountAsync(id, CancellationToken.None);
            if (captured?.AccountId != null && credentials != null)
            {
                var account = await credentials.GetAccountAsync("litnet.com", captured.AccountId);
                if (account == null) throw new InvalidOperationException("Выбранный аккаунт удалён.");
                accounts["litnet.com"] = account;
            }
        }
        var manualHost = request.CredentialHost ?? (request.Urls.Count > 0 ? Host(request.Urls[0]) : null);
        if (manualHost != null && manualHost != "litnet.com" && !string.IsNullOrWhiteSpace(request.Login) && !string.IsNullOrWhiteSpace(request.Password))
        {
            var saved = accounts.GetValueOrDefault(manualHost)?.Credential;
            if (saved?.Login != request.Login || saved?.Password != request.Password) accounts.Remove(manualHost);
        }
        return new DownloadRequest
        {
            Urls = request.Urls.ToArray(), Formats = request.Formats.ToArray(),
            FormatByUrl = request.FormatByUrl?.ToDictionary(p => p.Key, p => p.Value),
            Login = request.Login, Password = request.Password, CredentialHost = request.CredentialHost,
            AccountIdByHost = request.AccountIdByHost?.ToDictionary(p => p.Key, p => p.Value),
            AccountHostByUrl = accountHosts,
            AccountSnapshots = accounts, CapturedLitnet = captured, MirrorByUrl = mirrors,
            NoImage = request.NoImage, Start = request.Start, End = request.End,
            BoostyFollowPostLinks = request.BoostyFollowPostLinks,
            SeparateEditions = request.SeparateEditions,
            StartName = request.StartName, EndName = request.EndName
        };
    }

    private static BookRecord NewRecord(string url, DownloadRequest request) => new()
    {
        Url = url,
        Formats = request.FormatsFor(url).ToList(),
        NoImage = request.NoImage,
        BrowserMode = request.BrowserMode,
        BoostyFollowPostLinks = request.BoostyFollowPostLinks && IsBoostyPostUrl(request, url),
        SeparateEditions = request.SeparateEditions && BookEditionService.CanLookup(request.CanonicalUrl(url)),
        AccountId = request.MirrorByUrl?.GetValueOrDefault(url)?.TrustCredentials == false ? null
            : request.AccountSnapshots?.GetValueOrDefault(request.AccountHostFor(url))?.Id,
        AccountHost = request.AccountHostFor(url),
        Start = request.Start, End = request.End, StartName = request.StartName, EndName = request.EndName
    };

    private static bool IsBoostyPostUrl(DownloadRequest request, string url)
        => DownloadRequest.IsBoostyPost(request.CanonicalUrl(url));

    /// <summary>Сведения о скачанной книге — из того, что вернуло ядро.</summary>
    private void FillRecord(BookRecord record, BookInfo info)
    {
        record.Title = info.Title;
        record.Author = info.Author;
        record.AuthorUrl = info.AuthorUrl;
        record.CoAuthors = info.CoAuthors.ToList();
        record.SeriaName = info.SeriaName;
        record.SeriaNumber = info.SeriaNumber;
        record.SeriaUrl = info.SeriaUrl;
        record.Annotation = info.Annotation;
        record.Chapters = info.Chapters;
        record.IsAudio = info.IsAudio;
        record.AudioTracks = info.AudioTracks;
        if (info.IsAudio) record.Formats = [FormatSupport.AudioZip];
        record.LastChapter = info.LastChapter;
        record.CoverPath = info.Cover == null ? null : platform.SaveThumbnail(info.Cover, CoverThumbnails.RecordPath(record.Id));
    }

    /// <summary>Не скачалось — берём что успели узнать из карточки книги (если ядро до неё дошло).</summary>
    private void FillRecord(BookRecord record, BookPreview preview)
    {
        if (preview == null)
        {
            return;
        }

        record.Title = preview.Title;
        record.Author = preview.Author;
        record.AuthorUrl = preview.AuthorUrl;
        record.SeriaName = preview.Seria;
        record.SeriaUrl = preview.SeriaUrl;
        record.Annotation = preview.Annotation;
        // Битая картинка — SaveThumbnail вернёт null, запись будет без обложки
        record.CoverPath = preview.Cover == null ? null : platform.SaveThumbnail(preview.Cover, CoverThumbnails.RecordPath(record.Id));
    }

    /// <summary>Короткая ошибка — в статус; очищенный стек — построчно в обычный журнал.</summary>
    private void WriteException(Job job, string summary, Exception exception)
    {
        job.FullTrace?.Write("download-exception", summary + Environment.NewLine + exception);
        if (job.Cancelled) return;
        Write(job, LogText.CleanLines(ReadLines(summary)).FirstOrDefault());
        // Очищаем строки вместе до добавления времени: продолжения заголовков и ключей тоже секретны.
        // AppendLog сохраняет прежние лимиты журнала, но больше не обрезает весь стек как одну строку.
        foreach (var line in LogText.CleanLines(ReadLines(exception.ToString())))
        {
            if (job.Cancelled) break;
            AppendLog(job, line);
        }
        NotifyChanged();

        static IEnumerable<string> ReadLines(string text)
        {
            using var reader = new StringReader(text);
            for (var count = 0; count < 128 && reader.ReadLine() is { } line; count++)
                yield return line;
        }
    }

    /// <summary>Строка журнала от ядра или от нас: в журнал, в статус и (не чаще раза в секунду) в шторку.</summary>
    private void Write(Job job, string line)
    {
        job.FullTrace?.Write("download", line);
        if (job.Cancelled || string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        line = LogText.Clean(line);
        AppendLog(job, line);
        job.Status = line.Length > 300 ? line[..300] + "…" : line;
        if (line.StartsWith("Аудиотрек ", StringComparison.Ordinal) && line.EndsWith(" загружен", StringComparison.Ordinal))
            Interlocked.Increment(ref job.AudioTracks);
        if (line.StartsWith("Загружаю главу", StringComparison.Ordinal) ||
            line.StartsWith("Использую сохранённый текст главы", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref job.Chapters);
        }

        lock (_sync)
        {
            // Под _sync и с повторной проверкой: после Cancel хвост задания не перепишет текст в шторке.
            // Обновлять уведомление чаще раза в секунду бессмысленно, а Android начинает такие обновления пропускать
            if (!job.Cancelled && DateTime.UtcNow - _lastNotificationUpdate > TimeSpan.FromSeconds(1))
            {
                _lastNotificationUpdate = DateTime.UtcNow;
                var total = job.Request.Urls.Count;
                var prefix = total > 1 ? $"[{job.Current}/{total}] " : string.Empty;
                platform.UpdateBackgroundWork(prefix + job.Status);
            }
        }

        NotifyChanged();
    }

    /// <summary>Строка «Подробного журнала»: только в журнал (статус и шторку не трогает), только если он включён.</summary>
    private void DebugLine(Job job, string line)
    {
        job.FullTrace?.Write("download-debug", line);
        if (!job.Debug || job.Cancelled)
        {
            return;
        }

        AppendLog(job, "[отладка] " + line);
        NotifyChanged();
    }

    private void AppendLog(Job job, string line)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(job, _job) || job.LogCleared) return;
            var entry = $"{DateTime.Now:HH:mm:ss} {LogText.Clean(line)}";
            lock (job.Log)
            {
                job.Log.Add(entry);
                job.LogCharacters += entry.Length;
                var max = job.Debug ? MaxDebugLogLines : MaxLogLines;
                var maxCharacters = job.Debug ? 512 * 1024 : 128 * 1024;
                while (job.Log.Count > max || job.LogCharacters > maxCharacters)
                {
                    job.LogCharacters -= job.Log[0].Length;
                    job.Log.RemoveAt(0);
                }
            }
            _persistentLog.Append(entry);
        }
    }

    private static IReadOnlyList<T> Copy<T>(List<T> list)
    {
        lock (list)
        {
            return list.ToList();
        }
    }

    /// <summary>
    /// Ядро пишет в лог очень часто (каждая глава и картинка) — склеиваем обновления UI:
    /// не больше одной перерисовки за 200 мс.
    /// </summary>
    private void NotifyChanged()
    {
        if (Interlocked.Exchange(ref _changePending, 1) == 1)
        {
            return;
        }

        _ = Task.Delay(200).ContinueWith(_ =>
        {
            Interlocked.Exchange(ref _changePending, 0);
            Changed?.Invoke();
        });
    }

    /// <summary>
    /// Удаляет остатки прошлых запусков, сохраняя все рабочие файлы текущей сессии.
    /// </summary>
    public static void CleanupLeftovers() => TemporaryWorkspace.CleanupPreviousSessions();

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // подчистится при следующем запуске (CleanupLeftovers)
        }
    }

    private static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
        catch
        {
            // временные файлы подчистятся при следующем запуске
        }
    }

    // Синхронный отчёт не оставляет колбэки, способные затереть статус завершённого задания.
    private sealed class StorageProgressReporter(Action<StorageProgress> report) : IProgress<StorageProgress>
    {
        public void Report(StorageProgress value) => report(value);
    }

    private static string NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Есть ли среди вложенных исключений (в том числе в AggregateException) исключение типа T.</summary>
    private static bool HasInner<T>(Exception ex) where T : Exception => ex switch
    {
        null => false,
        T => true,
        AggregateException aggregate => aggregate.InnerExceptions.Any(HasInner<T>),
        _ => HasInner<T>(ex.InnerException)
    };

    /// <summary>
    /// Одно задание (нажатие «Скачать»): запрос, отмена и всё, что видит интерфейс. Фоновая часть пишет
    /// только сюда, поэтому «хвост» отменённого задания не может испортить журнал, файлы или карточку следующего.
    /// </summary>
    private sealed class Job(DownloadRequest request)
    {
        public DownloadRequest Request { get; } = request;

        /// <summary>Ядро токен не принимает — BookPipeline по нему закрывает HttpClient; хранилище обрывает копирование.</summary>
        public CancellationTokenSource Cts { get; } = new();

        /// <summary>Задание отменено. Ставится только под DownloadManager._sync и раньше Cts.Cancel().</summary>
        public volatile bool Cancelled;

        /// <summary>Задание держит foreground-сервис (снимается в Cancel или Finish). Только под _sync.</summary>
        public bool HoldsService;

        public FullDiagnosticTrace FullTrace { get; init; }
        public IDisposable FullLogHold;
        /// <summary>«Подробный журнал» включён на момент запуска (см. AppSettings.DebugLog).</summary>
        public bool Debug { get; init; }

        public volatile string Status = "Подготовка…";
        public volatile BookPreview Preview;
        public volatile int Current;
        public volatile bool MangaLimitExceeded;

        /// <summary>Миниатюра обложки карточки: адрес для интерфейса и файл в кэше (его удаляем при смене карточки).</summary>
        public volatile string PreviewCoverUrl;
        public string PreviewCoverPath;

        /// <summary>Счётчик глав текущей книги (через Interlocked).</summary>
        public int Chapters;
        public int AudioTracks;
        public int WarningCount;
        public int LogCharacters;
        public bool LogCleared;

        // Пишутся из фонового потока, читаются из UI — только под lock на сам список
        public readonly List<string> Log = [];
        public readonly List<SavedFile> Saved = [];
        public readonly List<string> Errors = [];
        public readonly List<string> Warnings = [];
    }
}
