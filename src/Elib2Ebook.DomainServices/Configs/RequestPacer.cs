using System.Diagnostics;

namespace Elib2Ebook.DomainServices.Configs;

/// <summary>Общий интервал между началами запросов, включая параллельные картинки и второй клиент сайта.</summary>
public sealed class RequestPacer
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<TimeSpan> _interval;
    private readonly Func<TimeSpan> _now;
    private readonly Func<TimeSpan, CancellationToken, Task> _wait;
    private TimeSpan? _lastStart;
    private readonly SiteRequestPolicy _sitePolicy;

    public RequestPacer(Options options, SiteRequestPolicy sitePolicy = null)
        : this(() => GetInterval(options, Random.Shared.NextDouble()), sitePolicy: sitePolicy) { }

    /// <summary>Монотонные часы и ожидание можно подменить для проверки без настоящих пауз.</summary>
    public RequestPacer(Func<TimeSpan> interval, Func<TimeSpan> now = null,
        Func<TimeSpan, CancellationToken, Task> wait = null, SiteRequestPolicy sitePolicy = null)
    {
        _interval = interval;
        _now = now ?? (() => Stopwatch.GetElapsedTime(0));
        _wait = wait ?? ((duration, token) => Task.Delay(duration, token));
        _sitePolicy = sitePolicy ?? SiteRequestPolicy.Shared;
    }

    public TimeSpan GetMinimumInterval(Uri uri) => _sitePolicy.GetMinimumInterval(uri);
    public void ObserveResponse(Uri uri, HttpResponseMessage response) => _sitePolicy.ObserveResponse(uri, response);

    public static TimeSpan GetInterval(Options options, double sample)
    {
        sample = Math.Clamp(sample, 0, 1);
        var seconds = options.DelayMode switch
        {
            1 => 0,
            2 => 0.6 + sample * 0.9,
            3 => 5 + sample * 5,
            4 => double.IsFinite(options.CustomDelaySeconds)
                ? Math.Clamp(options.CustomDelaySeconds, 0.01, 120) : 1,
            _ => Math.Max(0, options.Delay)
        };
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>Начинает отправку под блокировкой, но ожидает сетевой ответ уже без неё.</summary>
    public async Task<T> SendAsync<T>(Func<Task<T>> send, CancellationToken cancellationToken, Uri uri = null,
        Action<TimeSpan> onInterval = null)
    {
        ArgumentNullException.ThrowIfNull(send);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Task<T> pending;
        try
        {
            _sitePolicy.ThrowIfBlocked(uri);
            var interval = _interval();
            var minimum = _sitePolicy.GetMinimumInterval(uri);
            onInterval?.Invoke(interval > minimum ? interval : minimum);
            if (_lastStart.HasValue)
            {
                var remaining = interval - (_now() - _lastStart.Value);
                if (remaining > TimeSpan.Zero)
                    await _wait(remaining, cancellationToken).ConfigureAwait(false);
            }

            using var reservation = await _sitePolicy.EnterAsync(uri, interval, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _lastStart = _now();
            // Следующий ожидающий не должен получить слот до фактического вызова отправки.
            // Сам Task ответа остаётся вне блокировки: запросы могут выполняться параллельно.
            pending = send();
        }
        finally
        {
            _gate.Release();
        }
        return await pending.ConfigureAwait(false);
    }
}
