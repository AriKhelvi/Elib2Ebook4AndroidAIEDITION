namespace Elib2Ebook.DomainServices.Configs;

/// <summary>Сетевые бюджеты после очереди: соединение с заголовками и простой чтения.</summary>
public sealed record RequestTimeoutSettings(TimeSpan HeadersTimeout, TimeSpan ReadIdleTimeout)
{
    public static RequestTimeoutSettings FromOptions(Options options)
    {
        var legacy = options.Timeout > 0 ? options.Timeout : 120;
        return new(Seconds(options.HeadersTimeoutSeconds, legacy), Seconds(options.ReadIdleTimeoutSeconds, legacy));
    }

    private static TimeSpan Seconds(double? value, int fallback)
        => TimeSpan.FromSeconds(value is { } seconds && double.IsFinite(seconds) && seconds > 0
            ? Math.Clamp(seconds, 0.01, 3600) : fallback);
}

public enum RequestTimeoutPhase { ConnectionAndHeaders, ResponseBodyIdle, OptionalImage }

/// <summary>Таймаут остаётся TaskCanceledException для старых обработчиков, но не является отменой пользователя.</summary>
public sealed class RequestPhaseTimeoutException : TaskCanceledException
{
    public RequestTimeoutPhase Phase { get; }
    public TimeSpan Timeout { get; }
    public string Host { get; }

    public RequestPhaseTimeoutException(RequestTimeoutPhase phase, TimeSpan timeout, Uri uri, Exception inner = null)
        : base(MessageFor(phase, timeout), new TimeoutException(null, inner))
    {
        Phase = phase;
        Timeout = timeout;
        Host = uri?.IsAbsoluteUri == true ? uri.IdnHost : null;
    }

    private static string MessageFor(RequestTimeoutPhase phase, TimeSpan timeout)
        => phase switch
        {
            RequestTimeoutPhase.ResponseBodyIdle => $"Сайт не передавал данные {timeout.TotalSeconds:0.##} сек.",
            RequestTimeoutPhase.OptionalImage => "Истекло время загрузки изображения.",
            _ => $"Не удалось установить соединение и получить заголовки за {timeout.TotalSeconds:0.##} сек."
        };
}

/// <summary>Отдельный таймер с подменяемыми часами; пользовательская отмена всегда сохраняет приоритет.</summary>
internal sealed class RequestDeadline : IDisposable
{
    private readonly CancellationTokenSource _timer;
    private readonly CancellationTokenSource _linked;
    public CancellationToken Token => _linked.Token;
    public bool Expired => _timer.IsCancellationRequested;

    public RequestDeadline(TimeSpan timeout, TimeProvider timeProvider, CancellationToken token)
    {
        _timer = new CancellationTokenSource(timeout, timeProvider);
        _linked = CancellationTokenSource.CreateLinkedTokenSource(token, _timer.Token);
    }
    public void Dispose() { _linked.Dispose(); _timer.Dispose(); }
}
