// ============================================================================
// E2E для Android — диагностика (Настройки → Отладка): готовый сценарий проверок с подробным журналом
// ----------------------------------------------------------------------------
// [AI-EDITION] Сгенерировано ИИ (Claude, Anthropic) под присмотром человека. Стабильность не гарантируется — см. android/README.md.
// ============================================================================
//
// Зачем: проверить на настоящем телефоне или читалке то, что не проверить в облаке и на ПК, — сертификаты сайтов
// в сети пользователя, обход блокировок по IP, встроенные корни на старом Android, сохранение файлов, фоновый
// сервис, миниатюры. Пользователь нажимает одну кнопку, сценарий идёт в фоне (под foreground-сервисом), журнал
// сохраняется файлом в подпапку diagnostics папки книг — его и присылают разработчикам.
//
// Формат журнала: строки «#» — шапка и итог (в шапке — пометка для ИИ-агентов, см. BuildInfo.AgentNote),
// «== N. шаг ==» — начало шага, «[ok]/[FAIL]/[warn]/[skip]» — проверки, «[i]» — сведения, «ядро |», «tls |» — строки
// ядра и проверок сертификатов во время пробного скачивания. Паролей и логинов в журнале нет.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Misc;
using Microsoft.Extensions.FileProviders;

namespace E2E.Droid.Services;

/// <summary>Сценарий диагностики. Зарегистрирован в DI как singleton (см. MauiProgram): переживает уход со страницы.</summary>
public sealed class DiagnosticsRunner(
    AppSettings settings,
    IBookStorage storage,
    IPlatformServices platform,
    DownloadManager downloads,
    ToastService toasts,
    ILogStorage logStorage,
    OwnerDiagnosticsService ownerDiagnostics = null)
{
    /// <summary>Открытый пример для пробного скачивания; доступность сайта проверяется при каждом запуске.</summary>
    public const string DefaultTestUrl = "https://tl.rulate.ru/book/273770";
    public const string ScenarioVersion = "2026-12-16.1";

    private const int TestChapters = 2;
    private const int MaxLines = 6000;
    private const int MaxLogChars = 512 * 1024;
    private const int SiteParallelism = 6;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Куда ядро ходит по IP в обход блокировок, с настоящим именем сайта в заголовке Host. Адреса — как в
    /// src/ExternalServices: AuthorTodayGetter (_apiIp, _systemIp) и ReadliGetter (_host).
    /// </summary>
    private static readonly (string Ip, string Host, string Why, string SiteUrl)[] BypassTargets =
    [
        ("185.26.98.195", "api.author.today", "author.today: API, когда api.author.today недоступен", "https://author.today/"),
        ("185.26.98.195", "author.today", "author.today: сайт в обход блокировки", "https://author.today/"),
        ("213.227.140.81", "readli.net", "readli: всегда по IP (обход Cloudflare)", "https://readli.net/")
    ];

    private readonly List<string> _log = [];
    private readonly List<SiteDiagnosticResult> _siteResults = [];
    private readonly List<string> _applicationProblems = [];
    private IReadOnlyList<SiteDiagnosticCase> _allSiteCases = [];
    private SiteRateLimitScope _rateLimits = new();
    private CancellationTokenSource _cts;
    private CancellationToken _diagnosticUserToken;
    private readonly BoundedFileLog _structuredLog = new(Path.Combine(FileSystem.AppDataDirectory, "logs", "diagnostics-events.jsonl"), 4 * 1024 * 1024);
    private FullDiagnosticTrace _fullTrace;

    /// <summary>1 — идёт запуск или сценарий (защита от двойного нажатия, как в DownloadManager).</summary>
    private int _busy;

    private int _ok;
    private int _failed;
    private int _skipped;
    private int _warnings;
    private int _logChars;
    private bool _logTruncated;
    private bool _completed;
    private BoundedFileLog _runLog;
    private IReadOnlyList<string> _previousDiagnostic = [];

    /// <summary>Обложка пробной книги — для шага с миниатюрой.</summary>
    private byte[] _cover;
    private string _coverMime;

    /// <summary>Интерфейс перерисовывается. Может вызываться из фонового потока!</summary>
    public event Action Changed;

    public bool IsRunning => Volatile.Read(ref _busy) == 1;
    public bool IsAllSitesRun { get; private set; }
    public IReadOnlyList<SiteDiagnosticResult> SiteResults
    {
        get { lock (_log) return _siteResults.ToArray(); }
    }

    /// <summary>Очистка недоступна, в том числе пока скачивание ожидает разрешения Android.</summary>
    public bool CanClearLogs => !IsRunning && !downloads.IsBusy;

    /// <summary>Какой шаг идёт сейчас.</summary>
    public string Status { get; private set; }

    /// <summary>Итог последнего запуска; null — ещё не запускали.</summary>
    public string Summary { get; private set; }

    /// <summary>Журнал в подпапке diagnostics папки книг (для «Поделиться»); null — не сохранился.</summary>
    public SavedFile Result { get; private set; }

    /// <summary>Путь последнего отчёта; не меняется вслед за настройкой папки после сохранения.</summary>
    public string ResultLocation { get; private set; }

    public IReadOnlyList<string> Log
    {
        get
        {
            lock (_log)
            {
                return _log.ToList();
            }
        }
    }

    /// <summary>
    /// Журнал для отправки: шапка, затем краткий итог со всеми проблемами (чтобы и обрезанная вставка в чат была
    /// полезной), затем всё подряд. Так он сохраняется в файл и копируется.
    /// </summary>
    public IReadOnlyList<string> ReportLines
    {
        get
        {
            var log = Log;
            var head = log.TakeWhile(l => l.StartsWith('#')).ToList();
            // Строки «#» (шапка, легенда с «[FAIL]» и «[skip]») — не проблемы
            // В массовом режиме итог сайтов уже дан таблицей: не дублируем каждый внутренний FAIL в краткой шапке.
            IEnumerable<string> problemLog;
            lock (_log) problemLog = IsAllSitesRun ? _applicationProblems.ToArray() : log;
            var problems = problemLog
                .Where(l => !l.StartsWith('#') && (l.Contains("[FAIL]", StringComparison.Ordinal) || l.Contains("[warn]", StringComparison.Ordinal) || l.Contains("[skip]", StringComparison.Ordinal)))
                .Select(l => "#   " + FirstLine(StripTime(l)))
                .ToList();

            var result = new List<string>(head);
            if (Summary != null)
            {
                result.Add($"# Кратко: {Summary}");
            }
            if (IsAllSitesRun)
            {
                result.Add("# Итог по сайтам/примерам: " + SiteDiagnosticBatch.DescribeSummary(SiteResults));
                result.Add($"# Проверки приложения: прошло {_ok}, ошибок {_failed}, предупреждений {_warnings}, пропущено {_skipped}. Эти числа не прибавляются к сайтам.");
                result.Add($"# Каталог примеров: {SiteDiagnosticCatalog.Version}; итог по каждому примеру сохраняется независимо от ограничения журнала.");
                result.Add("# Сайт | Статус | Секунды | Пример | Подробности");
                foreach (var site in SiteResults)
                    result.Add($"# {site.Case.SiteHost} | {site.StatusLabel} | {site.Duration.TotalSeconds:0.0} | {site.Case.Id}: {site.Case.BookUrl ?? "—"} | {LogText.Clean(site.Detail)}");
            }

            result.Add(_completed ? "# Сценарий выполнен до конца; результат относится только к выполненным проверкам." : "# Сценарий не завершён; отсутствие ошибок не означает успешную проверку.");
            if (_logTruncated) result.Add("# Журнал ограничен по размеру: часть ранних подробностей удалена, итоговые счётчики сохранены.");
            result.Add(problems.Count == 0
                ? IsAllSitesRun ? "# В проверках приложения замечаний нет; результаты сайтов перечислены выше." : "# В сохранённых строках замечаний нет."
                : $"# {(IsAllSitesRun ? "Замечания к проверкам приложения" : "Ошибки, предупреждения и пропуски")} ({problems.Count}):");
            result.AddRange(problems);
            result.AddRange(log.Skip(head.Count));
            if (!log.Any(line => line.StartsWith("# E2E-REPORT ", StringComparison.Ordinal)))
                result.AddRange(_structuredLog.Read());
            return result;

            static string StripTime(string line) => line.Length > 13 && line[2] == ':' && line[5] == ':' && line[8] == '.' ? line[13..] : line;

            static string FirstLine(string line)
            {
                var end = line.IndexOf('\n');
                return end < 0 ? line : line[..end].TrimEnd('\r') + " …";
            }
        }
    }

    /// <summary>Запуск из UI-потока (может спросить разрешения). Повторное нажатие, пока идёт, ничего не делает.</summary>
    public Task StartAsync() => StartCoreAsync(false);

    /// <summary>Отдельный проход по каталогу сайтов: по одному короткому анонимному примеру.</summary>
    public Task StartAllSitesAsync() => StartCoreAsync(true);

    private async Task StartCoreAsync(bool allSites)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            return;
        }

        var started = false;
        IDisposable reservation = null;
        try
        {
            // Резервируем до диалогов разрешений: обычное скачивание не должно вклиниться во время await.
            if (!downloads.TryReserveDiagnostics(out reservation))
            {
                toasts.Show("Сейчас идёт скачивание — запустите диагностику, когда оно закончится");
                return;
            }

            try
            {
                if (!await storage.EnsureWriteAccessAsync())
                {
                    toasts.Show("Нет доступа к папке книг для сохранения диагностики. Выберите доступную папку в настройках", ToastKind.Error);
                    return;
                }
            }
            catch (InvalidOperationException ex)
            {
                toasts.Show(LogText.Clean(ex.Message), ToastKind.Error, 10);
                return;
            }

            if (allSites && GetAllSitesSettingsProblem(settings) is { } settingsProblem)
            {
                // Старый отчёт остаётся доступен; finally освобождает обе блокировки запуска.
                toasts.Show("Проверка всех сайтов не запущена. " + settingsProblem, ToastKind.Error, 15);
                return;
            }

            await platform.RequestNotificationPermissionAsync();

            lock (_log) { _log.Clear(); _siteResults.Clear(); _applicationProblems.Clear(); }
            IsAllSitesRun = allSites;
            _ok = _failed = _skipped = _warnings = _logChars = 0;
            _logTruncated = _completed = false;
            _runLog = new BoundedFileLog(Path.Combine(FileSystem.AppDataDirectory, "logs", "diagnostics-last.log"));
            _previousDiagnostic = _runLog.Read();
            _runLog.Reset();
            _cover = null;
            _coverMime = null;
            Summary = null;
            Result = null;
            ResultLocation = null;
            Status = "Запускаю…";
            _cts = new CancellationTokenSource();
            _fullTrace = ownerDiagnostics?.Capture;
            _fullTrace?.Write("diagnostics-settings", System.Text.Json.JsonSerializer.Serialize(settings));
            var ct = _cts.Token;

            // Тот же foreground-сервис, что у скачивания: свёрнутое приложение Android не остановит
            var hold = downloads.KeepServiceAlive("Диагностика E2E: запуск…", _cts.Cancel);
            started = true;
            Changed?.Invoke();

            _ = Task.Run(async () =>
            {
                try
                {
                    await RunAsync(ct, allSites);
                }
                catch (Exception ex)
                {
                    Line($"# Диагностика прервалась: {ex}");
                }
                finally
                {
                    try
                    {
                        if (ownerDiagnostics != null)
                            await ownerDiagnostics.AutoSaveAsync(_fullTrace, ReportLines);
                    }
                    finally
                    {
                        try { hold.Dispose(); }
                        finally
                        {
                            reservation.Dispose();
                            Interlocked.Exchange(ref _cts, null)?.Dispose();
                            Volatile.Write(ref _busy, 0);
                            Changed?.Invoke();
                        }
                    }
                }
            });
        }
        finally
        {
            if (!started)
            {
                reservation?.Dispose();
                Volatile.Write(ref _busy, 0);
            }
        }
    }

    /// <summary>Остановить: текущий шаг прерывается, остальные пропускаются, журнал всё равно сохраняется.</summary>
    public void Cancel()
    {
        try { _cts?.Cancel(); }
        catch (ObjectDisposedException) { /* Сценарий успел завершиться до нажатия. */ }
    }

    /// <summary>Очищает только внутренние журналы. Книги, история и экспортированные TXT остаются.</summary>
    public bool TryClearLogs(out string error)
    {
        error = "Дождитесь окончания скачивания или диагностики";
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return false;
        try
        {
            if (!downloads.TryClearLogs(() =>
                {
                    new BoundedFileLog(Path.Combine(FileSystem.AppDataDirectory, "logs", "diagnostics-last.log")).Delete();
                    StartupLog.Clear();
                    _structuredLog.Delete();
                    lock (_log)
                    {
                        _runLog = null;
                        _log.Clear();
                        _siteResults.Clear();
                        _applicationProblems.Clear();
                        _allSiteCases = [];
                        IsAllSitesRun = false;
                        _previousDiagnostic = [];
                        _ok = _failed = _skipped = _warnings = _logChars = 0;
                        _logTruncated = _completed = false;
                        Summary = Status = null;
                        Result = null;
                        ResultLocation = null;
                    }
                })) return false;
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = "Не удалось удалить все внутренние журналы. Попробуйте ещё раз";
            return false;
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
            Changed?.Invoke();
        }
    }

    /// <summary>Сохраняет журнал последнего скачивания файлом в папку загрузок (с шапкой о сборке).</summary>
    public async Task<SavedFile> SaveDownloadLogAsync()
    {
        var lines = Header("журнал скачивания").Concat(downloads.Log)
            .Concat(downloads.StructuredReport)
            .Concat(StartupLog.FailedLines().Select(l => "# Предыдущий неудачный запуск: " + l));
        return await SaveTextAsync(BuildInfo.LogFileName(platform.AppVersion), lines);
    }

    private async Task RunAsync(CancellationToken ct, bool allSites)
    {
        _diagnosticUserToken = ct;
        _structuredLog.Reset();
        _rateLimits = new SiteRateLimitScope();
        IsAllSitesRun = allSites;
        _allSiteCases = allSites ? SiteDiagnosticCatalog.Entries : [];
        var total = Stopwatch.StartNew();
        foreach (var line in Header("журнал диагностики"))
        {
            Line(line);
        }

        Line("# Обозначения: [ok] — проверка прошла, [FAIL] — ошибка, [warn] — ограничение или подозрение, [skip] — пропущена, [i] — сведения.");
        Line("# HTTP-ответ и успешный TLS не доказывают работу загрузчика. Проверка примеров не гарантирует работу всех книг сайта.");
        using var network = new NetworkDiagnostics(platform, Info,
            _fullTrace == null ? null : line => _fullTrace.Write("network", line));

        var steps = allSites ? new (string Name, Func<CancellationToken, Task> Run)[]
        {
            ("Устройство и приложение", StepEnvironmentAsync),
            ("Сохранённые журналы", StepHistoryAsync),
            ("FB2, EPUB, Unicode и изображения без сети", StepFormatsAsync),
            ("Примеры всех сайтов", StepAllSitesAsync)
        } : new (string Name, Func<CancellationToken, Task> Run)[]
        {
            ("Устройство и приложение", StepEnvironmentAsync),
            ("Сохранённые журналы", StepHistoryAsync),
            ("FB2, EPUB, Unicode и изображения без сети", StepFormatsAsync),
            ("Встроенные корневые сертификаты", StepRootsAsync),
            ("Фоновый сервис", StepServiceAsync),
            ("Хранилище: запись, удаление, отмена", StepStorageAsync),
            ("Сертификаты и доступность сайтов", StepSitesAsync),
            ("Обход блокировок по IP", StepBypassAsync),
            ("Мосты, встроенные корни и подмена", StepOldDeviceAsync),
            ("Пробная книга и регрессии загрузчиков", StepTestDownloadAsync),
            ("Миниатюра обложки", StepThumbnailAsync)
        };

        for (var i = 0; i < steps.Length; i++)
        {
            if (ct.IsCancellationRequested)
            {
                _skipped += allSites ? Math.Max(0, steps.Length - i - 1) : steps.Length - i;
                Line("# Остановлено — остальные шаги пропущены");
                break;
            }

            await RunStepAsync(i + 1, steps.Length, steps[i].Name, steps[i].Run, ct);
        }

        if (allSites)
        {
            var finished = SiteResults.Select(result => result.Case.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var item in _allSiteCases.Where(item => !finished.Contains(item.Id)))
                RecordSiteResult(new(item, ct.IsCancellationRequested ? SiteDiagnosticStatus.Cancelled : SiteDiagnosticStatus.Error,
                    ct.IsCancellationRequested ? "Не проверено: диагностику остановили" : "Проверка не выполнена из-за ошибки сценария", TimeSpan.Zero));
        }

        _completed = !ct.IsCancellationRequested;
        Summary = (allSites ? SiteDiagnosticBatch.DescribeSummary(SiteResults) + $". Проверки приложения: OK {_ok}, ошибок {_failed}, предупреждений {_warnings}, пропусков {_skipped}"
            : $"Проверок {_ok + _failed + _warnings}: прошло {_ok}, ошибок {_failed}, предупреждений {_warnings}, пропущено {_skipped}") + $" — за {total.Elapsed:mm\\:ss}" +
                  (ct.IsCancellationRequested ? " (остановлено)" : string.Empty);
        Line(string.Empty);
        Line($"# Итог: {Summary}");
        Line($"# Конец: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");

        Status = "Сохраняю журнал…";
        Changed?.Invoke();
        var reportFolder = $"{storage.DestinationLabel}/diagnostics";
        Line($"# Папка отчёта диагностики: {reportFolder}");
        try
        {
            Result = await SaveTextAsync(BuildInfo.LogFileName(platform.AppVersion), ReportLines, storage, "diagnostics");
            if (Result == null) throw new IOException("хранилище не вернуло сохранённый файл");
            ResultLocation = $"{reportFolder}/{Result.Name}";
        }
        catch (Exception ex)
        {
            Summary += $". Журнал не сохранился в «{reportFolder}» ({LogText.Clean(ex.Message)}) — скопируйте его кнопкой";
        }

        Status = ct.IsCancellationRequested ? "Остановлено" : "Готово";
        var where = Result != null ? $"Журнал: {ResultLocation}" : "Журнал можно скопировать в настройках";
        var siteErrors = allSites ? SiteResults.Count(site => site.Status == SiteDiagnosticStatus.Error) : 0;
        var siteIssues = allSites ? SiteResults.Count(site => site.Status is not (SiteDiagnosticStatus.Ok or SiteDiagnosticStatus.Error)) : 0;
        var failures = _failed + siteErrors;
        var passed = _completed && failures == 0 && _warnings == 0 && _skipped == 0 && siteIssues == 0 && Result != null;
        var outcome = !_completed ? "остановлена, проверка неполная"
            : failures > 0 ? $"ошибок {failures}"
            : _warnings > 0 || _skipped > 0 || siteIssues > 0 ? "завершена с предупреждениями, ограничениями или пропусками"
            : Result == null ? "журнал не сохранён" : "выполненные проверки прошли";
        toasts.Show($"Диагностика: {outcome}. {where}", passed ? ToastKind.Success : failures > 0 ? ToastKind.Error : ToastKind.Info, 8);
        if (!platform.IsInForeground)
        {
            platform.NotifyFinished("Диагностика E2E завершена", $"{Summary}. {where}");
        }
    }

    private async Task RunStepAsync(int number, int count, string name, Func<CancellationToken, Task> run, CancellationToken ct)
    {
        Status = $"Шаг {number} из {count}: {name}";
        platform.UpdateBackgroundWork($"Диагностика E2E — {Status}");
        Changed?.Invoke();

        Line(string.Empty);
        Line($"== {number}. {name} ==");
        var sw = Stopwatch.StartNew();
        try
        {
            await run(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Skip("шаг прерван: диагностику остановили");
        }
        catch (Exception ex)
        {
            Fail($"шаг упал: {ex}");
        }

        Info($"шаг занял {sw.Elapsed.TotalSeconds:0.0} с");
    }

    // ---------------------------------------------------------------- шаги

    private Task StepHistoryAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_previousDiagnostic.Count > 0 && !_previousDiagnostic.Any(line => line.StartsWith("# Конец:", StringComparison.Ordinal)))
        {
            Warn("прошлая диагностика прервалась до итоговой записи; ниже последние 100 сохранённых строк");
            foreach (var line in _previousDiagnostic.TakeLast(100)) Line("# Предыдущая диагностика: " + line);
        }
        var startup = StartupLog.FailedLines();
        if (startup.Count > 0)
        {
            Warn($"есть журнал прошлого неудачного запуска: {startup.Count} строк; ниже последние 150");
            foreach (var line in startup.TakeLast(150)) Line("# Предыдущий неудачный запуск: " + line);
        }
        else Info("журнала прошлого неудачного запуска нет; это не воспроизводит возможный сбой старта");

        var previous = downloads.Log;
        Info($"последний журнал скачивания: {previous.Count} строк; ниже последние 100, отдельный полный экспорт остаётся доступен");
        foreach (var line in previous.TakeLast(100)) Line("# Предыдущее скачивание: " + line);
        Info("исторические строки не относятся к текущим сетевым проверкам; журналы скачивания и запуска не изменены");
        return Task.CompletedTask;
    }

    private async Task StepFormatsAsync(CancellationToken ct)
    {
        var work = Path.Combine(TemporaryWorkspace.DiagnosticsDirectory, "formats-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            foreach (var check in await DiagnosticBookChecks.RunSelfTestAsync(work, ct, settings.SimpleEpub)) Report(check);
            var path = Path.Combine(work, "probe.log");
            var log = new BoundedFileLog(path, 16000);
            log.Append("Проверка журнала: Кириллица 🐈");
            log.Append("data:image/png;base64," + new string('A', 10000));
            var restored = new BoundedFileLog(path, 16000).Read();
            Check(restored.Count == 2 && restored[0].Contains("Кириллица 🐈") && !restored[1].Contains("AAAA"),
                "журнал на диске: повторное чтение, Unicode и удаление base64");
        }
        finally
        {
            TryDelete(work);
            Check(!Directory.Exists(work), "временные файлы локальной проверки удалены");
        }
    }

    private void Report(DiagnosticCheck check)
    {
        if (check.Warning) Warn(check.Message);
        else Check(check.Passed, check.Message);
    }

    private static IReadOnlyList<DiagnosticCheck> CheckProbeOutput(OperationReport report,
        Func<IReadOnlyList<DiagnosticCheck>> checkOutput, CancellationToken ct)
    {
        report.SetStage(DownloadStage.Validation);
        try
        {
            ct.ThrowIfCancellationRequested();
            var checks = checkOutput();
            ct.ThrowIfCancellationRequested();
            if (checks.Count == 0 || checks.Any(check => !check.Passed && !check.Warning))
                // Сообщения проверок могут содержать названия/пути. В структурированный итог они не попадают.
                report.OutputValidationFailed();
            else report.SetStage(DownloadStage.Completed);
            return checks;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            report.Fail(ex, cancelled: true);
            throw;
        }
    }

    private Task StepEnvironmentAsync(CancellationToken ct)
    {
        foreach (var (key, value) in platform.DescribeDevice())
        {
            Info($"{key}: {value}");
        }

        if (!platform.IsIgnoringBatteryOptimizations)
        {
            Info("Снять ограничение батареи: «Настройки» → «Скачивание» → «Работа в фоне ограничена»");
        }

        Info(Safe(() => $".NET: {RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSDescription}, " +
                        $"процесс {RuntimeInformation.ProcessArchitecture}, ядер {Environment.ProcessorCount}"));
        Info(Safe(() => $"Время: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} (UTC {DateTime.UtcNow:HH:mm:ss}), пояс {TimeZoneInfo.Local.Id}, " +
                        $"язык {CultureInfo.CurrentCulture.Name}"));
        Info(Safe(() => $"Память процесса: управляемая {GC.GetTotalMemory(false) / 1048576} МБ, всего {Environment.WorkingSet / 1048576} МБ"));
        foreach (var line in DescribeSettings(settings, storage, logStorage))
        {
            Info(line);
        }

        Info(Safe(() =>
        {
            var sites = SupportedSites.Sites;
            return $"Загрузчиков: {GetterResolver.GetterTypes.Count}; сайтов {sites.Count}: работают {sites.Count(s => s.Available)}, " +
                   $"отключены {sites.Count(s => s.DisabledReason != null)}";
        }));
        Info($"Без карточки до скачивания: {string.Join(", ", BookPipeline.NoPreviewGetters.Select(n => n.Split('.')[^1]))}");
        Ok("сведения собраны");
        return Task.CompletedTask;
    }

    private Task StepRootsAsync(CancellationToken ct)
    {
        var roots = CertificatePolicy.Roots;
        if (roots.Count == 0)
        {
            Fail("встроенных корней нет — на старых устройствах цепочки не достроятся");
            return Task.CompletedTask;
        }

        foreach (var root in roots)
        {
            Info($"{root.GetNameInfo(X509NameType.SimpleName, false)} — до {root.NotAfter:yyyy-MM-dd}, " +
                 $"SHA-256 {Convert.ToHexString(SHA256.HashData(root.RawData))[..16]}…");
        }

        Ok($"встроенных корней: {roots.Count}");
        var expiring = roots.Where(r => r.NotAfter < DateTime.Now.AddYears(1)).ToList();
        Check(expiring.Count == 0, expiring.Count == 0
            ? "все корни действуют ещё минимум год"
            : $"скоро истекают: {string.Join(", ", expiring.Select(r => r.GetNameInfo(X509NameType.SimpleName, false)))}");
        return Task.CompletedTask;
    }

    private async Task StepServiceAsync(CancellationToken ct)
    {
        // Сервис попросили при запуске диагностики; startForeground срабатывает чуть позже
        for (var i = 0; i < 50 && !platform.IsBackgroundWorkRunning; i++)
        {
            await Task.Delay(100, ct);
        }

        var state = platform.DescribeDevice().FirstOrDefault(kv => kv.Key == "Фоновый сервис").Value;
        Check(platform.IsBackgroundWorkRunning, platform.IsBackgroundWorkRunning
            ? $"foreground-сервис работает ({state})"
            : $"foreground-сервис не запустился за 5 с ({state}) — свёрнутое приложение Android может остановить");
        Info($"Приложение на экране: {YesNo(platform.IsInForeground)}");
    }

    private async Task StepStorageAsync(CancellationToken ct)
    {
        var root = Path.Combine(TemporaryWorkspace.DiagnosticsDirectory, "storage-" + Guid.NewGuid().ToString("N"));
        var probeDir = Path.Combine(root, "probe");
        var bigDir = Path.Combine(root, "big");
        var stamp = DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture);
        var cleanup = new List<SavedFile>();
        try
        {
            Directory.CreateDirectory(probeDir);
            await File.WriteAllTextAsync(Path.Combine(probeDir, $"E2E-проверка-{stamp}.txt"),
                "Проверка записи E2E. Файл удаляется сразу после проверки.", ct);
            Info($"папка сохранения: {storage.DestinationLabel}");

            var sw = Stopwatch.StartNew();
            var expectedBytes = Directory.GetFiles(probeDir).Sum(path => new FileInfo(path).Length);
            StorageProgress previous = null;
            var progressValid = true;
            var updates = 0;
            var saved = await storage.SaveTreeAsync(probeDir, f => { cleanup.Add(f); return f; }, ct,
                new InlineStorageProgress(p =>
                {
                    updates++;
                    progressValid &= p.TotalFiles == 1 && p.TotalBytes == expectedBytes &&
                                     p.CompletedFiles >= (previous?.CompletedFiles ?? 0) && p.CompletedFiles <= p.TotalFiles &&
                                     p.CopiedBytes >= (previous?.CopiedBytes ?? 0) && p.CopiedBytes <= p.TotalBytes;
                    previous = p;
                }));
            Check(saved.Count == 1, saved.Count == 1
                ? $"записан «{saved[0].Name}» ({saved[0].Size} байт, {saved[0].Mime}) за {sw.ElapsedMilliseconds} мс → {saved[0].Uri}"
                : $"записано файлов: {saved.Count}, ожидался 1");
            Check(progressValid && updates >= 3 && previous?.CompletedFiles == 1 && previous.CopiedBytes == expectedBytes,
                $"прогресс сохранения: {updates} отчётов, {previous?.CompletedFiles}/1 файлов, {previous?.CopiedBytes}/{expectedBytes} байт; счётчики не убывают");
            foreach (var file in saved)
            {
                Check(storage.Exists(file), "файл виден после записи");
                Check(storage.Delete(file), "файл удалён");
                Check(!storage.Exists(file), "после удаления файла нет");
            }

            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                try
                {
                    var leaked = await storage.SaveTreeAsync(probeDir, f => f, cancelled.Token);
                    Fail($"сохранение, отменённое заранее, всё же записало {leaked.Count} файл(ов)");
                    foreach (var file in leaked)
                    {
                        storage.Delete(file);
                    }
                }
                catch (OperationCanceledException)
                {
                    Ok("сохранение, отменённое заранее, ничего не записало");
                }
            }

            // Сначала небольшой файл, затем большой: отменяем из отчёта о записи второго,
            // чтобы проверить откат уже готового файла независимо от скорости устройства.
            Directory.CreateDirectory(bigDir);
            var firstPath = Path.Combine(bigDir, $"0-E2E-проверка-отката-{stamp}.txt");
            await File.WriteAllTextAsync(firstPath, "Этот файл должен исчезнуть при отмене следующего.", ct);
            var firstBytes = new FileInfo(firstPath).Length;
            var bigName = $"1-E2E-проверка-отмены-{stamp}.bin";
            await using (var big = File.Create(Path.Combine(bigDir, bigName)))
            {
                big.SetLength(2L * 1024 * 1024);
            }

            using (var midway = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var completed = new List<SavedFile>();
                var cancelledDuringCopy = false;
                sw.Restart();
                try
                {
                    var finished = await storage.SaveTreeAsync(bigDir, f =>
                    {
                        completed.Add(f);
                        cleanup.Add(f);
                        return f;
                    }, midway.Token, new InlineStorageProgress(p =>
                    {
                        if (p.CompletedFiles == 1 && p.CopiedBytes > firstBytes && p.CopiedBytes < p.TotalBytes)
                        {
                            cancelledDuringCopy = true;
                            midway.Cancel();
                        }
                    }));
                    Fail($"ожидалась отмена посреди второго файла, но сохранение вернуло {finished.Count} файл(ов)");
                    foreach (var file in finished)
                    {
                        storage.Delete(file);
                    }
                }
                catch (OperationCanceledException) when (cancelledDuringCopy && !ct.IsCancellationRequested)
                {
                    Ok($"копирование второго файла прервано из отчёта о прогрессе через {sw.ElapsedMilliseconds} мс");
                    Check(completed.Count == 1 && completed.All(f => !storage.Exists(f)),
                        $"откат после отмены: первый файл удалён (полностью записано до отмены: {completed.Count})");
                    Info($"Недописанный файл «{bigName}» тоже не должен оставаться в папке; его URI интерфейс хранилища не возвращает, отсутствие проверяется вручную.");
                }
            }

            ct.ThrowIfCancellationRequested();
            var expectedError = new InvalidOperationException("Пробная ошибка диагностики после копирования");
            SavedFile beforeError = null;
            try
            {
                await storage.SaveTreeAsync(probeDir, f =>
                {
                    beforeError = f;
                    cleanup.Add(f);
                    throw expectedError;
                }, ct);
                Fail("хранилище не передало ошибку подготовки сохранённого файла");
            }
            catch (InvalidOperationException ex) when (ReferenceEquals(ex, expectedError))
            {
                Check(beforeError != null && !storage.Exists(beforeError), "откат после ошибки: скопированный файл удалён");
            }
        }
        finally
        {
            // Только файлы этого сценария; повторное удаление уже откатившихся файлов безвредно.
            foreach (var file in cleanup) storage.Delete(file);
            TryDelete(root);
        }
    }

    // Обычный Progress<T> откладывает колбэк: для отмены точно посреди копирования он не подходит.
    private sealed class InlineStorageProgress(Action<StorageProgress> report) : IProgress<StorageProgress>
    {
        public void Report(StorageProgress value) => report(value);
    }

    private async Task StepSitesAsync(CancellationToken ct)
    {
        var targets = SupportedSites.Sites.Where(s => s.Available).Select(s => s.Url).Distinct().ToList();
        Info($"сайтов: {targets.Count}; по {SiteParallelism} одновременно, таймаут {ProbeTimeout.TotalSeconds:0} с; " +
             $"прокси {MaskProxy(settings.Proxy)} (как у ядра)");
        Info("этот шаг проверяет соединение и сертификаты; HTTP 403/404/429/5xx отмечается предупреждением, а загрузчики проверяются отдельно");

        using var gate = new SemaphoreSlim(SiteParallelism);
        var results = await Task.WhenAll(targets.Select(async url =>
        {
            await gate.WaitAsync(ct);
            try
            {
                if (_rateLimits.TryGetReason(url, out var reason))
                {
                    Skip(reason);
                    return null;
                }
                var result = await TlsProbe.ProbeAsync(new Uri(url), null, settings.Proxy, ProbeTimeout, ct, fullTrace: _fullTrace);
                // Не ответил за 20 с — пробуем ещё раз с таймаутом из настроек (до 120 с): так качает само приложение.
                // Отличает медленный сайт от недоступного
                var longTimeout = TimeSpan.FromSeconds(Math.Min(settings.Timeout, 120));
                if (result.TimedOut && longTimeout > ProbeTimeout)
                {
                    var first = result.Outcome;
                    result = await TlsProbe.ProbeAsync(new Uri(url), null, settings.Proxy, longTimeout, ct, fullTrace: _fullTrace);
                    result.Lines.Insert(1, $"      Повтор с таймаутом {longTimeout.TotalSeconds:0} с (из настроек); первая попытка: {first}");
                }

                // Дополнительная проба при доступном TCP. Различие результатов не доказывает
                // конкретную причину: влиять могут сеть, VPN и временное состояние сервера.
                if (!result.Ok && result.TcpConnected)
                {
                    var tls12 = await TlsProbe.ProbeAsync(new Uri(url), null, settings.Proxy, ProbeTimeout, ct, System.Security.Authentication.SslProtocols.Tls12, fullTrace: _fullTrace);
                    result.Tls12HttpStatusCode = tls12.HttpStatusCode;
                    result.Lines.Insert(1, tls12.Ok
                        ? $"      Проба TLS 1.2: ОТКРЫЛСЯ — {tls12.Outcome}. Результат отличается; причина может быть в сети или временном состоянии сервера"
                        : $"      Проба TLS 1.2: тоже не открылся — {tls12.Outcome}");
                }

                RecordProbeRateLimit(url, result);
                Report(result);
                return result;
            }
            finally
            {
                gate.Release();
            }
        }));

        Info(TlsProbe.DescribeSummary(results.Where(result => result != null)));
    }

    private async Task StepBypassAsync(CancellationToken ct)
    {
        foreach (var (ip, host, why, siteUrl) in BypassTargets)
        {
            ct.ThrowIfCancellationRequested();
            if (_rateLimits.TryGetReason(siteUrl, out var reason))
            {
                Skip($"{why}: {reason}");
                continue;
            }
            Info($"{why}: https://{ip}/ с Host: {host}");
            var result = await TlsProbe.ProbeAsync(new Uri($"https://{ip}/"), host, settings.Proxy, ProbeTimeout, ct, fullTrace: _fullTrace);
            RecordProbeRateLimit(siteUrl, result);
            Report(result);
            if (result.TlsSeen)
            {
                Info(result.SystemErrors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)
                    ? "  .NET сверял имя сертификата с IP (Host для TLS не используется) — имя сверила политика по Host"
                    : "  .NET сверял имя сертификата с Host — подмены имени нет");
            }
        }
    }

    private async Task StepOldDeviceAsync(CancellationToken ct)
    {
        // Мосты Let's Encrypt: сайты, не присылающие Root YE/YR, должны доходить до ISRG Root X1 системой Android
        var bridges = CertificatePolicy.Bridges;
        Check(bridges.Count > 0, $"мостовых сертификатов: {bridges.Count} " +
                                 $"({string.Join("; ", bridges.Select(b => $"{b.GetNameInfo(X509NameType.SimpleName, false)} ← {b.GetNameInfo(X509NameType.SimpleName, true)}"))})");

        // Старый Android без ISRG Root X1: цепочку author.today (Let's Encrypt) — только по встроенным корням
        const string sampleUrl = "https://author.today/";
        if (_rateLimits.TryGetReason(sampleUrl, out var skippedReason))
        {
            Skip(skippedReason);
        }
        else
        {
            var sample = await TlsProbe.ProbeAsync(new Uri(sampleUrl), null, settings.Proxy, ProbeTimeout, ct, fullTrace: _fullTrace);
            RecordProbeRateLimit(sampleUrl, sample);
            if (sample.Leaf == null)
            {
                Skip($"не удалось получить сертификат author.today: {sample.Outcome}");
            }
            else
            {
                var reason = CertificatePolicy.TryChainWithBundledRoots(sample.Leaf, sample.Sent);
                Check(reason == null, reason == null
                    ? "цепочка author.today строится по одним встроенным корням — на Android без ISRG Root X1 сайты Let's Encrypt откроются"
                    : $"по встроенным корням цепочка не строится: {reason}");
            }
        }

        // И обратное: подставной сертификат на то же имя политика не пропускает
        var forged = TlsProbe.CheckForgedRejected("author.today");
        Check(forged != null, forged != null
            ? $"подставной сертификат отклонён: {forged}"
            : "ПОДСТАВНОЙ СЕРТИФИКАТ ПРИНЯТ — проверка сертификатов не работает");
    }

    private async Task StepAllSitesAsync(CancellationToken ct)
    {
        Info($"Каталог {SiteDiagnosticCatalog.Version}: примеров {_allSiteCases.Count}; анонимно, последовательно, запрашивается одна глава каждого примера.");
        Info("Сохранённые логины, пароли и кэши сеансов/глав не используются. Файлы временные. Для комиксов проверяется CBZ с изображениями, для текста — FB2 и EPUB.");
        Info($"На текстовый пример отводится {SiteDiagnosticBatch.SiteTimeout.TotalSeconds:0} с. Для CBZ добавляется время на страницы и паузы, до {SiteDiagnosticBatch.MaxComicTimeout.TotalMinutes:0} минут в сумме. Завершение отмены может занять время. Некоторые сайты возвращают всю книгу одним ответом.");
        Info("Успех означает проверенный файл текущего примера; HTTP 200 сам по себе успехом не считается. Пропуски и ограничения доступа не доказывают ошибку загрузчика.");
        // Считываем задержку перед каждой пробой. Предыдущая книга могла загружаться несколько минут.
        var probes = _allSiteCases.Select(item => WithProbeTimeout(item, settings));
        await SiteDiagnosticBatch.RunAsync(probes, RunSiteProbeAsync, RecordSiteResult, ct);
    }

    private void RecordSiteResult(SiteDiagnosticResult result)
    {
        lock (_log) _siteResults.Add(result);
        var text = $"{result.Case.SiteHost} ({result.Case.Id}): {result.StatusLabel}; {result.Detail}; {result.Duration.TotalSeconds:0.0} с";
        var kind = result.Status switch
        {
            SiteDiagnosticStatus.Ok => "ok",
            SiteDiagnosticStatus.Error => "FAIL",
            SiteDiagnosticStatus.Skipped or SiteDiagnosticStatus.Cancelled => "skip",
            _ => "warn"
        };
        // Сайты считаются по результатам случаев, а не вместе с локальными проверками форматов.
        Line($"[{kind}] {text}");
        Changed?.Invoke();
    }

    private static TimeSpan MaximumDelay(AppSettings current)
        => RequestPacer.GetInterval(new Options
        {
            Delay = current.Delay, DelayMode = current.DelayMode, CustomDelaySeconds = current.CustomDelaySeconds
        }, 1);

    internal static SiteDiagnosticCase WithProbeTimeout(SiteDiagnosticCase item, AppSettings current)
    {
        if (!item.Images || !item.CanRun) return item;

        // Базовое время остаётся на карточку, обложку, оглавление, сборку и проверку. На каждую страницу
        // добавляем до 2 с передачи и максимальную паузу перед запросом. Если размер выпуска
        // заранее неизвестен, берём 40 страниц с небольшим запасом к проверенным 37 у InkStory.
        var minimum = SiteRequestPolicy.Shared.GetMinimumInterval(new Uri(item.BookUrl));
        var interval = Math.Max(minimum.TotalSeconds, MaximumDelay(current).TotalSeconds);
        var seconds = SiteDiagnosticBatch.SiteTimeout.TotalSeconds + (item.EstimatedPages ?? 40) * (2 + interval);
        var timeout = TimeSpan.FromSeconds(Math.Min(Math.Ceiling(seconds), SiteDiagnosticBatch.MaxComicTimeout.TotalSeconds));
        return item with { Timeout = timeout };
    }

    private static string GetAllSitesSettingsProblem(AppSettings current)
    {
        var interval = MaximumDelay(current);
        var budget = SiteDiagnosticBatch.SiteTimeout.TotalSeconds;
        if (interval.TotalSeconds < budget) return null;

        return $"Задержка между запросами до {interval.TotalSeconds:0.##} с не меньше общего лимита текстового примера ({budget:0.##} с). " +
            "В «Настройки → Сеть → Задержка» поставьте ползунок в положение 2 (стандартная) или выберите меньшую задержку для короткой диагностики.";
    }

    private static Options CreateSiteProbeOptions(SiteDiagnosticCase item, string work, AppSettings current)
        => new()
        {
            Url = [item.BookUrl], Format = item.Images ? ["cbz"] : ["fb2", "epub"],
            SimpleEpub = !item.Images && current.SimpleEpub,
            Start = item.StartChapter, End = item.StartChapter, NoImage = !item.Images, Additional = false, Cover = false,
            Login = null, Password = null, AuthCachePath = "", ChapterCachePath = "", AllowAudioDownload = false,
            Timeout = Math.Clamp(current.Timeout, 1, 60), Delay = current.Delay, DelayMode = current.DelayMode,
            HeadersTimeoutSeconds = Math.Clamp(current.HeadersTimeoutSeconds, 1, 60),
            ReadIdleTimeoutSeconds = Math.Clamp(current.ReadIdleTimeoutSeconds, 1, 60),
            CustomDelaySeconds = current.CustomDelaySeconds,
            Proxy = string.IsNullOrWhiteSpace(current.Proxy) ? null : current.Proxy.Trim(),
            BookNamePattern = "diagnostic-probe", SavePath = Path.Combine(work, "out"), TempPath = Path.Combine(work, "tmp")
        };

    private static string GetSiteMinimumDelayProblem(Uri url, double requestTimeout, double operationTimeout)
    {
        var minimum = SiteRequestPolicy.Shared.GetMinimumInterval(url);
        var budget = operationTimeout;
        if (minimum == TimeSpan.Zero || minimum.TotalSeconds < budget) return null;
        return $"Обязательная пауза сайта {url.IdnHost} — {minimum.TotalSeconds:0.##} с, общий лимит примера — {budget:0.##} с. " +
            "Пауза не помещается в короткую диагностику. Проверьте обычным скачиванием; пауза сайта не сокращается.";
    }

    private async Task<SiteProbeOutcome> RunSiteProbeAsync(SiteDiagnosticCase item, CancellationToken ct)
    {
        // Настройки можно изменить, пока предыдущий пример проверяется в фоне.
        if (GetAllSitesSettingsProblem(settings) is { } settingsProblem)
            return new(SiteDiagnosticStatus.Skipped, "Не проверено из-за настроек приложения. " + settingsProblem);
        if (!Uri.TryCreate(item.BookUrl, UriKind.Absolute, out var url) || url.Scheme is not ("https" or "http") || url.UserInfo.Length > 0)
            return new(SiteDiagnosticStatus.Error, "Некорректный адрес примера в каталоге");
        if (GetSiteMinimumDelayProblem(url, Math.Clamp(settings.Timeout, 1, 60), item.Timeout.TotalSeconds) is { } minimumProblem)
            return new(SiteDiagnosticStatus.Skipped, minimumProblem);
        if (!GetterResolver.IsSupported(url))
            return new(SiteDiagnosticStatus.Skipped, "Для адреса примера нет включённого загрузчика в этой сборке");

        Status = $"Сайт {SiteResults.Count + 1} из {_allSiteCases.Count}: {item.SiteHost}";
        platform.UpdateBackgroundWork("Диагностика E2E — " + Status);
        Changed?.Invoke();
        Info($"{item.Id}: {item.BookUrl}; глава {item.StartChapter}; {item.Limitation}");
        var work = Path.Combine(TemporaryWorkspace.DiagnosticsDirectory, "site-" + Guid.NewGuid().ToString("N"));
        var options = CreateSiteProbeOptions(item, work, settings);
        var siteMinimum = SiteRequestPolicy.Shared.GetMinimumInterval(url).TotalSeconds;
        var minimumInterval = Math.Max(siteMinimum, RequestPacer.GetInterval(options, 0).TotalSeconds);
        var maximumInterval = Math.Max(siteMinimum, RequestPacer.GetInterval(options, 1).TotalSeconds);
        var interval = minimumInterval == maximumInterval ? $"{minimumInterval:0.##}" : $"{minimumInterval:0.##}–{maximumInterval:0.##}";
        Info($"{item.Id}: соединение и заголовки {options.HeadersTimeoutSeconds} с, простой чтения {options.ReadIdleTimeoutSeconds} с, общий лимит примера {item.Timeout.TotalSeconds:0} с; интервал {interval} с (режим {options.DelayMode}). Пауза расходует только общий лимит примера.");
        var hadWarnings = false;
        var cleanupFailed = false;
        SiteProbeOutcome outcome;
        var report = new OperationReport();
        using var reportScope = report.Activate();
        Action<string> trace = line => Line("  tls | " + line);
        CertificatePolicy.Traced += trace;
        try
        {
            var logger = new CallbackLogger(line => Line("  ядро | " + line), message =>
            {
                hadWarnings = true;
                Line($"[warn] {item.SiteHost}: {message}");
            }, debug: settings.DebugLog ? line => Line("  отладка ядра | " + line) : null, fullTrace: _fullTrace);
            var result = await BookPipeline.RunAsync(options, logger, null, ct, fullTrace: _fullTrace, report: report);
            ct.ThrowIfCancellationRequested();
            Info(item.Images
                ? $"{item.SiteHost}: файлов комикса {result.Files.Count}; проверяю архив и изображения, текстовый счётчик глав не используется"
                : $"{item.SiteHost}: получено глав {result.Info.Chapters}, файлов {result.Files.Count}; проверяю содержимое");
            var checks = CheckProbeOutput(report,
                () => SiteDiagnosticBatch.CheckOutput(item, result.Info.Chapters, result.Files, ct), ct);
            foreach (var check in checks)
                Line($"[{(check.Warning ? "warn" : check.Passed ? "ok" : "FAIL")}] {item.SiteHost}: {check.Message}");
            outcome = SiteDiagnosticBatch.Evaluate(checks, result.Info.Chapters, hadWarnings);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            if (report.Failure == null) report.Fail(ex, cancelled: true);
            throw;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            report.Fail(ex);
            _fullTrace?.Write("diagnostics-probe-exception", ex.ToString());
            Info($"{item.SiteHost}: причина остановки пробы — {ex.GetType().Name}: {LogText.Clean(ex.Message)}");
            throw;
        }
        finally
        {
            CertificatePolicy.Traced -= trace;
            TryDelete(work);
            cleanupFailed = Directory.Exists(work);
            if (ct.IsCancellationRequested && !_diagnosticUserToken.IsCancellationRequested) report.ProbeBudgetExpired();
            foreach (var entry in report.ExportLines()) _structuredLog.Append(entry);
            Line($"[{(cleanupFailed ? "warn" : "ok")}] {item.SiteHost}: временные файлы {(cleanupFailed ? "не удалось удалить; очистка не завершилась" : "удалены")}");
        }
        return cleanupFailed && outcome.Status == SiteDiagnosticStatus.Ok
            ? new(SiteDiagnosticStatus.Warning, "Файлы проверены, но очистка временных файлов не завершилась")
            : outcome;
    }

    private async Task StepTestDownloadAsync(CancellationToken ct)
    {
        var selected = string.IsNullOrWhiteSpace(settings.DebugTestUrl) ? DefaultTestUrl : settings.DebugTestUrl;
        var probes = new (string Label, string Url, int Start, int End)[]
        {
            ("Пробная книга", selected, 1, TestChapters),
            ("Rulate: граница 100–101", "https://tl.rulate.ru/book/129557", 100, 101),
            ("Bllate: граница 100–101", "https://bllate.org/book/17227", 100, 101),
            ("Litmarket: названия и диапазон", "https://litmarket.ru/books/devochki-iz-proshloy-zhizni-1", 1, 2),
            ("RanobeLib: содержимое глав", "https://ranobelib.me/ru/29609--mikkakan-no-koufuku", 1, 2)
        };
        Info("5 коротких примеров, до 10 глав; текст — FB2 и EPUB из одного ответа, манга и комиксы — CBZ. Полные книги не запрашиваются намеренно, но некоторые сайты возвращают весь текст одним ответом.");
        Info("Rulate 129557 и Bllate 17227: проверяются позиции 100–101 на книгах, предоставленных пользователем. Это проверка перехода на вторую страницу оглавления и сохранения обеих глав в FB2/EPUB.");
        Info("Совпадение количества глав не доказывает их позиции в оглавлении: для анализа сохраняются сообщения загрузчика и последнее название главы. Для комиксов проверяются архив и изображения.");
        Info("Вход не выполняется. Ошибка доступа не доказывает дефект приложения; выбранные главы не доказывают полноту всей книги. Через 3 минуты запрашивается отмена примера; завершение обработки может занять время.");
        foreach (var probe in probes)
        {
            ct.ThrowIfCancellationRequested();
            Status = probe.Label;
            platform.UpdateBackgroundWork("Диагностика E2E — " + Status);
            Changed?.Invoke();
            await RunDownloadProbeAsync(probe.Label, probe.Url, probe.Start, probe.End, ct);
        }
    }

    private async Task RunDownloadProbeAsync(string label, string text, int start, int end, CancellationToken ct)
    {
        if (FormatSupport.IsAudio(text))
        {
            Skip($"{label}: аудиокнига требует отдельной проверки треков. Короткая диагностика глав не скачивает аудио целиком; для проверки используйте обычное скачивание с подробным журналом.");
            return;
        }
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.UserInfo.Length > 0)
        {
            Fail($"{label}: нужна ссылка HTTP/HTTPS без логина и пароля в адресе");
            return;
        }
        if (_rateLimits.TryGetReason(text, out var reason))
        {
            Skip($"{label}: {reason}");
            return;
        }
        if (!GetterResolver.IsSupported(url))
        {
            Skip($"{label}: для {url.Host} нет включённого загрузчика в этой сборке");
            return;
        }

        if (GetSiteMinimumDelayProblem(url, settings.Timeout, TimeSpan.FromMinutes(3).TotalSeconds) is { } minimumProblem)
        {
            Skip($"{label}: {minimumProblem}");
            return;
        }
        var work = Path.Combine(TemporaryWorkspace.DiagnosticsDirectory, "download-" + Guid.NewGuid().ToString("N"));
        var formats = FormatSupport.ForDownload(text, ["fb2", "epub"]);
        var comic = formats.Contains("cbz");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        var options = new Options
        {
            Url = [url.ToString()], Format = formats,
            SimpleEpub = formats.Contains("epub") && settings.SimpleEpub,
            Timeout = settings.Timeout, Delay = settings.Delay, DelayMode = settings.DelayMode,
            HeadersTimeoutSeconds = settings.HeadersTimeoutSeconds, ReadIdleTimeoutSeconds = settings.ReadIdleTimeoutSeconds,
            CustomDelaySeconds = settings.CustomDelaySeconds,
            Proxy = string.IsNullOrWhiteSpace(settings.Proxy) ? null : settings.Proxy.Trim(),
            Start = start, End = end, NoImage = !comic && !settings.Images, Additional = false, Cover = false, AllowAudioDownload = false,
            BookNamePattern = settings.BookNamePattern,
            SavePath = Path.Combine(work, "out"), TempPath = Path.Combine(work, "tmp")
        };
        Info($"{label}: {url}; позиции {start}–{end}, {(comic ? "CBZ" : "FB2 + EPUB")}, картинки {YesNo(!options.NoImage)}, без входа; файлы временные");
        Action<string> trace = line => Line("  tls | " + line);
        CertificatePolicy.Traced += trace;
        var sw = Stopwatch.StartNew();
        var report = new OperationReport();
        using var reportScope = report.Activate();
        try
        {
            var logger = new CallbackLogger(line => Line("  ядро | " + line), message => Warn($"{label}: {message}"),
                debug: settings.DebugLog ? line => Line("  отладка ядра | " + line) : null, fullTrace: _fullTrace);
            // Необязательное превью отключено: не запрашиваем оглавление и обложку второй раз.
            var result = await BookPipeline.RunAsync(options, logger, null, limit.Token, fullTrace: _fullTrace, report: report);
            _cover ??= result.Info.Cover;
            var checks = CheckProbeOutput(report, () =>
            {
                if (comic)
                {
                    Info($"{label}: за {sw.Elapsed.TotalSeconds:0.0} с получено файлов {result.Files.Count}; проверяю CBZ и изображения");
                    var item = new SiteDiagnosticCase("download-probe", url.Host, text, null, null, Images: true, StartChapter: start);
                    return SiteDiagnosticBatch.CheckOutput(item, result.Info.Chapters, result.Files, limit.Token);
                }
                var textChecks = new List<DiagnosticCheck>();
                Info($"{label}: за {sw.Elapsed.TotalSeconds:0.0} с получено глав {result.Info.Chapters}, последняя «{result.Info.LastChapter}», обложка {result.Info.Cover?.Length ?? 0} байт");
                textChecks.Add(new(result.Info.Chapters > 0, $"{label}: есть непустые главы"));
                if (result.Info.Chapters != end - start + 1)
                    Warn($"{label}: запрошено {end - start + 1}, получено {result.Info.Chapters}; возможны короткая книга, закрытые главы или ошибка диапазона — см. журнал ядра");
                else Ok($"{label}: количество глав соответствует диапазону {start}–{end}");
                var books = result.Files.Where(f => f.EndsWith(".fb2", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".epub", StringComparison.OrdinalIgnoreCase)).ToList();
                textChecks.Add(new(books.Count == 2 && books.Select(Path.GetExtension).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 2,
                    $"{label}: созданы оба формата, файлов книги {books.Count}, дополнительных {result.Files.Count - books.Count}"));
                foreach (var file in books)
                {
                    limit.Token.ThrowIfCancellationRequested();
                    Info($"{label}: {Path.GetExtension(file)} — {new FileInfo(file).Length} байт");
                    textChecks.AddRange(DiagnosticBookChecks.CheckFile(file, result.Info.Chapters));
                }
                return textChecks;
            }, limit.Token);
            foreach (var check in checks) Report(check);
            limit.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            if (report.Failure == null) report.Fail(ex, cancelled: true);
            throw;
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            report.ProbeBudgetExpired();
            Warn($"{label}: проверка не завершена за 3 минуты; это ограничение диагностики, а не доказательство неработоспособности сайта");
        }
        catch (AudioDownloadNotAllowedException)
        {
            Skip($"{label}: карточка оказалась аудиокнигой. Короткая диагностика глав не скачивает аудиокниги целиком; проверяйте обычным скачиванием с подробным журналом.");
        }
        catch (Exception ex)
        {
            _rateLimits.Record(text, ex);
            Fail($"{label}: скачивание не удалось за {sw.Elapsed.TotalSeconds:0.0} с: {ex}");
            report.Fail(ex);
            if (CertificatePolicy.LastRejection != null) Info($"последний отказ по сертификату: {CertificatePolicy.LastRejection}");
        }
        finally
        {
            CertificatePolicy.Traced -= trace;
            TryDelete(work);
            Check(!Directory.Exists(work), $"{label}: временные книги удалены");
            foreach (var entry in report.ExportLines()) _structuredLog.Append(entry);
        }
    }

    private Task StepThumbnailAsync(CancellationToken ct)
    {
        if (_cover == null)
        {
            Skip("у пробной книги нет обложки — проверять нечего");
            return Task.CompletedTask;
        }

        var sw = Stopwatch.StartNew();
        var path = platform.SaveThumbnail(_cover, CoverThumbnails.NewPreviewPath());
        if (path == null)
        {
            Fail($"миниатюра не получилась (исходник {_cover.Length} байт, {_coverMime ?? "тип неизвестен"})");
            return Task.CompletedTask;
        }

        try
        {
            var size = new FileInfo(path).Length;
            Ok($"миниатюра {size} байт за {sw.ElapsedMilliseconds} мс (исходник {_cover.Length} байт, {_coverMime ?? "тип неизвестен"})");

            var url = CoverThumbnails.UrlFor(path);
            Check(url != null, $"адрес для интерфейса: {url ?? "нет"}");

            var provider = new CoverFileProvider(new NullFileProvider());
            var served = provider.GetFileInfo(url ?? string.Empty);
            Check(served.Exists && served.Length == size, served.Exists
                ? $"встроенный браузер получит файл по адресу ({served.Length} байт)"
                : "по адресу миниатюры файл не находится");
            Check(!provider.GetFileInfo("_covers/../books.json").Exists, "файлы вне папок миниатюр не отдаются");
        }
        finally
        {
            try
            {
                File.Delete(path);
            }
            catch
            {
                // кэш подчистится при запуске
            }
        }

        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- проверка одного адреса

    private void RecordProbeRateLimit(string siteUrl, TlsProbeResult result)
    {
        _rateLimits.Record(siteUrl, result.HttpStatusCode);
        _rateLimits.Record(siteUrl, result.Tls12HttpStatusCode);
    }

    /// <summary>Строки проверки — одним блоком (сайты проверяются параллельно) и в счётчики.</summary>
    private void Report(TlsProbeResult result)
    {
        if (result.HttpBlocked)
        {
            Interlocked.Increment(ref _warnings);
        }
        else if (result.Ok)
        {
            Interlocked.Increment(ref _ok);
        }
        else
        {
            Interlocked.Increment(ref _failed);
        }

        lock (_log)
        {
            for (var index = 0; index < result.Lines.Count; index++)
            {
                var line = result.Lines[index];
                if (index == 0 && result.Tls12HttpStatusCode.HasValue)
                    line += $"; отдельная проба TLS 1.2: HTTP {result.Tls12HttpStatusCode}, результат штатного режима не изменён";
                AddLine(line);
            }
        }

        Changed?.Invoke();
    }

    // ---------------------------------------------------------------- журнал и общее

    /// <summary>Шапка журнала: сборка, устройство в двух словах и пометка для ИИ-агентов.</summary>
    private IEnumerable<string> Header(string what)
    {
        yield return $"# E2E для Android — {what}";
        yield return $"# Сценарий диагностики {ScenarioVersion}";
        yield return $"# Версия {platform.AppVersion} ({BuildInfo.Kind(platform.AppVersion)}), сборка {platform.BuildNumber}, " +
                     $"коммит {BuildInfo.Commit}, ядро Elib2Ebook {BuildInfo.CoreVersion}";
        yield return $"# {BuildInfo.AgentNote(platform.AppVersion)}";
        yield return $"# Записано: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}";
        yield return $"# Папка журналов: {logStorage.DestinationLabel}";
    }

    /// <summary>Настройки одной-двумя строками — без паролей и адреса прокси с логином.</summary>
    public static IEnumerable<string> DescribeSettings(AppSettings s, IBookStorage storage, ILogStorage logs = null)
    {
        yield return $"Настройки: текстовый формат по умолчанию {s.TextFormat}, упрощённый EPUB {YesNo(s.SimpleEpub)}, манга и комиксы — CBZ, картинки {YesNo(s.Images)}, " +
                     $"обложка файлом {YesNo(s.Cover)}, доп. файлы {YesNo(s.Additional)} [{string.Join(",", s.AdditionalTypes)}], " +
                     $"шаблон имени «{s.BookNamePattern}»";
        yield return $"Настройки: соединение/заголовки {s.HeadersTimeoutSeconds} с, простой чтения {s.ReadIdleTimeoutSeconds} с, режим задержки {s.DelayMode}, своя задержка {s.CustomDelaySeconds} с, прокси {MaskProxy(s.Proxy)}, " +
                     $"не проверять сертификаты {YesNo(s.AllowInsecureTls)}, подробный журнал {YesNo(s.DebugLog)}, " +
                     $"пропускать диалог скачивания {YesNo(s.AutoStartOnShare)}";
        yield return $"Сохранение книг: {storage.DestinationLabel}";
        if (logs != null) yield return $"Сохранение журналов: {logs.DestinationLabel}";
    }

    /// <summary>Прокси без логина и пароля: схема, хост, порт.</summary>
    public static string MaskProxy(string proxy)
    {
        if (string.IsNullOrWhiteSpace(proxy))
        {
            return "нет";
        }

        return Uri.TryCreate(proxy.Trim(), UriKind.Absolute, out var uri)
            ? $"{uri.Scheme}://{uri.Host}:{uri.Port}{(string.IsNullOrEmpty(uri.UserInfo) ? "" : " (с логином)")}"
            : "задан (не разобрать)";
    }

    private async Task<SavedFile> SaveTextAsync(string fileName, IEnumerable<string> lines, IBookStorage destination = null, string subfolder = "")
    {
        destination ??= logStorage;
        if (!await destination.EnsureWriteAccessAsync())
            throw new InvalidOperationException(ReferenceEquals(destination, storage)
                ? "Нет доступа к папке книг. Разрешите запись или выберите доступную папку в настройках."
                : "Нет доступа к папке журналов. Разрешите запись или выберите папку в «Отладке».");
        var dir = Path.Combine(TemporaryWorkspace.DiagnosticsDirectory, "out-" + Guid.NewGuid().ToString("N"));
        var output = Path.Combine(dir, subfolder);
        try
        {
            Directory.CreateDirectory(output);
            await File.WriteAllLinesAsync(Path.Combine(output, fileName), LogText.CleanLines(lines), new UTF8Encoding(false));
            var saved = await destination.SaveTreeAsync(dir, f =>
            {
                f.BookTitle = Path.GetFileNameWithoutExtension(fileName);
                return f;
            }, CancellationToken.None);
            return saved.FirstOrDefault();
        }
        finally
        {
            TryDelete(dir);
        }
    }

    private void Ok(string text) => Mark("ok", text, ref _ok);

    private void Fail(string text)
    {
        Mark("FAIL", text, ref _failed);
        NetworkDiagnostics.WriteSnapshot(platform, Info, "ошибка диагностики");
    }

    private void Warn(string text) => Mark("warn", text, ref _warnings);

    private void Skip(string text) => Mark("skip", text, ref _skipped);

    private void Check(bool condition, string text)
    {
        if (condition)
        {
            Ok(text);
        }
        else
        {
            Fail(text);
        }
    }

    private void Info(string text) => Line("[i] " + text);

    private void Mark(string kind, string text, ref int counter)
    {
        Interlocked.Increment(ref counter);
        if (IsAllSitesRun && kind != "ok")
        {
            lock (_log)
            {
                _applicationProblems.Add(LogText.Clean($"[{kind}] {text}"));
                if (_applicationProblems.Count > MaxLines) _applicationProblems.RemoveAt(0);
            }
        }
        Line($"[{kind}] {text}");
    }

    private void Line(string text)
    {
        lock (_log)
        {
            AddLine(text);
        }
    }

    /// <summary>Строка с отметкой времени; вызывать под lock (_log).</summary>
    private void AddLine(string text)
    {
        _fullTrace?.Write("diagnostics", text);
        text = LogText.Clean(text);
        var line = text.Length == 0 || text.StartsWith('#') ? text : $"{DateTime.Now:HH:mm:ss.fff} {text}";
        _runLog?.Append(line);
        _log.Add(line);
        _logChars += line.Length;
        while (_log.Count > MaxLines || _logChars > MaxLogChars)
        {
            // Шапка остаётся, подробности вытесняются старыми вперёд; свежий итог не теряется.
            var index = Math.Min(16, _log.Count - 1);
            _logChars -= _log[index].Length;
            _log.RemoveAt(index);
            _logTruncated = true;
        }
    }

    private static string Safe(Func<string> value)
    {
        try
        {
            return value();
        }
        catch (Exception ex)
        {
            return $"не узнать: {ex.GetType().Name}: {ex.Message}";
        }
    }

    private static string YesNo(bool value) => value ? "да" : "нет";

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
            // подчистится при запуске (DownloadManager.CleanupLeftovers)
        }
    }
}
