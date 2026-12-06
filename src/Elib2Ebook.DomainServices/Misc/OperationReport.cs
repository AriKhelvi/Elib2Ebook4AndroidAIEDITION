using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;

namespace Elib2Ebook.DomainServices.Misc;

public enum DownloadStage { Preparing, Initializing, Authorization, Preview, Downloading, Validation, Building, AdditionalFiles, Saving, Completed }
public enum DownloadFailureCategory { Cancelled, RateLimited, Authentication, AccessDenied, NotFound, Network, Tls, Timeout, InvalidResponse, IncompleteContent, Storage, Unknown, DiagnosticTimeout, ServerError, InvalidOutput }

/// <summary>Машиночитаемая причина. Текст исключения и реквизиты доступа сюда не попадают.</summary>
public sealed record DownloadFailure(DownloadFailureCategory Category, DownloadStage Stage,
    int? HttpStatus, string ExceptionType, string TimeoutPhase = null, double? RetryAfterSeconds = null)
{
    private static readonly ConditionalWeakTable<Exception, DownloadFailure> Recorded = new();
    public int HResult { get; init; }

    public static DownloadFailure Describe(Exception error, DownloadStage stage, bool cancelled = false)
    {
        if (Recorded.TryGetValue(error, out var recorded)) return recorded;
        var chain = new List<Exception>();
        for (var current = error; current != null && chain.Count < 16; current = current.InnerException) chain.Add(current);
        var http = chain.OfType<HttpRequestException>().FirstOrDefault(e => e.StatusCode != null)?.StatusCode;
        var timeout = chain.OfType<RequestPhaseTimeoutException>().FirstOrDefault();
        var limit = chain.OfType<SiteRequestLimitException>().FirstOrDefault();
        var access = chain.OfType<SiteAccessException>().FirstOrDefault();
        var category = cancelled ? DownloadFailureCategory.Cancelled
            : http == HttpStatusCode.TooManyRequests || limit != null ? DownloadFailureCategory.RateLimited
            : timeout != null || chain.Any(e => e is TimeoutException or TaskCanceledException) ? DownloadFailureCategory.Timeout
            : chain.Any(e => e is AuthenticationException) ? DownloadFailureCategory.Tls
            : http == HttpStatusCode.Unauthorized || access?.Reason == SiteAccessReason.AuthenticationRequired ? DownloadFailureCategory.Authentication
            : http == HttpStatusCode.Forbidden || access != null ? DownloadFailureCategory.AccessDenied
            : http == HttpStatusCode.NotFound ? DownloadFailureCategory.NotFound
            : (int?)http is >= 500 and <= 599 ? DownloadFailureCategory.ServerError
            : chain.Any(e => e is IncompleteBookException) || stage == DownloadStage.Validation && error is InvalidOperationException ? DownloadFailureCategory.IncompleteContent
            : stage == DownloadStage.Saving || chain.Any(e => e is UnauthorizedAccessException) ||
                stage is DownloadStage.Preparing or DownloadStage.Building && chain.Any(e => e is IOException) ? DownloadFailureCategory.Storage
            : chain.Any(e => e is JsonException or FormatException or InvalidDataException) ? DownloadFailureCategory.InvalidResponse
            : chain.Any(e => e is HttpRequestException or SocketException) ? DownloadFailureCategory.Network
            : DownloadFailureCategory.Unknown;
        return new(category, stage, http.HasValue ? (int)http.Value : null, error.GetType().Name,
            timeout?.Phase.ToString(), limit?.RetryAfter.TotalSeconds) { HResult = error.HResult };
    }

    /// <summary>Сохраняем этап на исходном исключении, не ломая существующие catch/fallback.</summary>
    public static DownloadFailure Remember(Exception error, DownloadStage stage, bool cancelled = false)
    {
        lock (Recorded)
        {
            if (Recorded.TryGetValue(error, out var existing))
            {
                if (!cancelled || existing.Category == DownloadFailureCategory.Cancelled) return existing;
                Recorded.Remove(error);
                var cancellation = existing with { Category = DownloadFailureCategory.Cancelled };
                Recorded.Add(error, cancellation);
                return cancellation;
            }
            var result = Describe(error, stage, cancelled);
            Recorded.Add(error, result);
            return result;
        }
    }

    public string UserSummary => $"Этап: {StageLabel(Stage)}. " + (Category switch
    {
        DownloadFailureCategory.Cancelled => "Скачивание отменено.",
        DownloadFailureCategory.RateLimited => "Сайт ограничил запросы; повторите после указанной паузы.",
        DownloadFailureCategory.Authentication => "Сайт не принял вход. Войдите заново во вкладке «Сайты».",
        DownloadFailureCategory.AccessDenied => HttpStatus == 403 ? "Сайт запретил доступ (HTTP 403)." : "Сайт требует подтверждения доступа.",
        DownloadFailureCategory.NotFound => "Сайт не нашёл страницу (HTTP 404).",
        DownloadFailureCategory.Tls => "Не удалось проверить сертификат сайта.",
        DownloadFailureCategory.Timeout => TimeoutPhase == "ResponseBodyIdle" ? "Сайт перестал передавать данные." : "Сайт не ответил за отведённое время.",
        DownloadFailureCategory.DiagnosticTimeout => "Истёк общий лимит диагностической проверки.",
        DownloadFailureCategory.IncompleteContent => "Получены не все главы. Полная книга не сохранена.",
        DownloadFailureCategory.InvalidResponse => "Ответ сайта не соответствует ожидаемому формату.",
        DownloadFailureCategory.Storage => "Не удалось сохранить файл. Проверьте папку и свободное место.",
        DownloadFailureCategory.Network => "Не удалось завершить сетевой запрос.",
        DownloadFailureCategory.ServerError => $"Сервер вернул ошибку (HTTP {HttpStatus}). Попробуйте позже.",
        DownloadFailureCategory.InvalidOutput => "Готовый файл не прошёл проверку содержимого.",
        _ => "Подробности — в журнале."
    });

    public static string StageLabel(DownloadStage stage) => stage switch
    {
        DownloadStage.Preparing => "подготовка", DownloadStage.Initializing => "инициализация сайта",
        DownloadStage.Authorization => "вход на сайт", DownloadStage.Preview => "карточка книги",
        DownloadStage.Downloading => "скачивание книги", DownloadStage.Validation => "проверка содержимого",
        DownloadStage.Building => "сборка файла", DownloadStage.AdditionalFiles => "дополнительные файлы",
        DownloadStage.Saving => "сохранение в выбранную папку", DownloadStage.Completed => "готово", _ => "неизвестен"
    };
}

public sealed class IncompleteBookException(string message) : IOException(message);

/// <summary>Одна операция и её HTTP-запросы. Только разрешённые поля; никакого raw HTTP или текста книги.</summary>
public sealed class OperationReport
{
    private static readonly AsyncLocal<OperationReport> Ambient = new();
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly List<object> _events = [];
    private readonly Dictionary<long, DownloadStage> _requests = [];
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly object _gate = new();
    private long _sequence;
    private int _dropped;
    public static OperationReport Current => Ambient.Value;
    public string OperationId { get; } = Guid.NewGuid().ToString("N");
    public DownloadStage Stage { get; private set; } = DownloadStage.Preparing;
    public DownloadFailure Failure { get; private set; }

    public IDisposable Activate()
    {
        var previous = Ambient.Value;
        Ambient.Value = this;
        return new Restore(() => Ambient.Value = previous);
    }
    private sealed class Restore(Action restore) : IDisposable { public void Dispose() => restore(); }
    private void Add(object data)
    {
        lock (_gate)
        {
            if (_events.Count == 4096) { _dropped++; return; }
            _events.Add(new { Schema = 1, OperationId, ElapsedMs = _clock.ElapsedMilliseconds, Data = data });
        }
    }
    public void SetStage(DownloadStage stage)
    {
        Stage = stage;
        Add(new { Event = "stage", Stage });
    }
    public long StartRequest(HttpRequestMessage request)
    {
        var id = Interlocked.Increment(ref _sequence);
        lock (_gate) { if (_requests.Count < 4096) _requests[id] = Stage; }
        // Query исключён: очиститель обычного журнала не должен портить JSON.
        var uri = request.RequestUri;
        var safeUrl = DownloadDiagnostics.SafeUri(uri?.IsAbsoluteUri == true ? new Uri(uri.GetLeftPart(UriPartial.Path)) : uri);
        Add(new { Event = "request", RequestId = id, Stage, Method = DownloadDiagnostics.Method(request.Method), Url = safeUrl[..Math.Min(safeUrl.Length, 512)] });
        return id;
    }
    public void RequestHeaders(long id, HttpResponseMessage response, long queueMs, long networkMs)
        => Add(new { Event = "headers", RequestId = id, Status = (int)response.StatusCode, QueueMs = queueMs, NetworkMs = networkMs,
            ContentType = DownloadDiagnostics.MediaType(response.Content), RetryAfter = DownloadDiagnostics.RetryAfter(response) });
    public void RequestFailed(long id, Exception error, bool cancelled = false)
    {
        DownloadStage stage;
        lock (_gate) { stage = _requests.GetValueOrDefault(id, Stage); _requests.Remove(id); }
        Add(new { Event = "request-failed", RequestId = id, Failure = DownloadFailure.Describe(error, stage, cancelled) });
    }
    public void BodyFinished(long id, long bytes)
    {
        lock (_gate) _requests.Remove(id);
        Add(new { Event = "body", RequestId = id, Bytes = bytes });
    }
    public DownloadFailure Fail(Exception error, bool cancelled = false)
    {
        Failure = DownloadFailure.Remember(error, Stage, cancelled);
        Add(new { Event = "failure", Failure });
        return Failure;
    }
    public void OutputValidationFailed()
    {
        // Проверка готового файла возвращает результат, а не исключение.
        // Не приписываем ей HTTP-код, сетевую причину или выдуманный тип исключения.
        SetStage(DownloadStage.Validation);
        Failure = new(DownloadFailureCategory.InvalidOutput, Stage, null, null);
        Add(new { Event = "output-validation-failed", Failure });
    }
    public void ProbeBudgetExpired()
    {
        // Лимит, сработавший при очистке после настоящего отказа, не заменяет его причину.
        if (Failure != null && Failure.Category != DownloadFailureCategory.Cancelled) return;
        Failure = new(DownloadFailureCategory.DiagnosticTimeout, Failure?.Stage ?? Stage,
            Failure?.HttpStatus, Failure?.ExceptionType ?? nameof(TimeoutException));
        Add(new { Event = "probe-budget-expired", Failure });
    }
    public IEnumerable<string> ExportLines()
    {
        object[] snapshot;
        lock (_gate) snapshot = _events.ToArray();
        yield return "# E2E structured report: JSON Lines, schema=1";
        foreach (var item in snapshot) yield return "# E2E-REPORT " + JsonSerializer.Serialize(item, Json);
        yield return "# E2E-REPORT " + JsonSerializer.Serialize(new { Schema = 1, OperationId, Event = "summary", Stage, Failure,
            Requests = Interlocked.Read(ref _sequence), DroppedEvents = _dropped }, Json);
    }
}
