using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;

namespace Elib2Ebook.DomainServices.Configs;

/// <summary>Ограничения конкретного сайта, общие для новых заданий и явно зарегистрированных зеркал.</summary>
public sealed class SiteRequestPolicy
{
    public static SiteRequestPolicy Shared { get; } = new();
    private readonly Func<TimeSpan> _now;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _wait;
    private readonly ConcurrentDictionary<string, Scope> _hosts = new(StringComparer.OrdinalIgnoreCase);

    // В жалобе 418 возникал уже при 5–10 с. 15 с — консервативный минимум,
    // а не обещание обойти лимиты сайта. Более длинная пользовательская пауза сохраняется.
    public SiteRequestPolicy(Func<TimeSpan> now = null,
        Func<TimeSpan, CancellationToken, Task> wait = null, Func<DateTimeOffset> utcNow = null)
    {
        _now = now ?? (() => Stopwatch.GetElapsedTime(0));
        _wait = wait ?? ((delay, token) => Task.Delay(delay, token));
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        var boovell = new Scope("boovell.ru", TimeSpan.FromSeconds(15));
        _hosts["boovell.ru"] = boovell;
        _hosts["www.boovell.ru"] = boovell;
    }

    /// <summary>Регистрация уже выбранного владельцем зеркала; сама по себе не разрешает передачу учётных данных.</summary>
    public bool RegisterSiteAlias(Uri site, Uri alias)
    {
        if (site?.IsAbsoluteUri != true || alias?.IsAbsoluteUri != true || alias.Scheme is not ("http" or "https")
            || !_hosts.TryGetValue(site.IdnHost, out var scope)) return false;
        return _hosts.TryAdd(alias.IdnHost, scope) || _hosts.TryGetValue(alias.IdnHost, out var existing) && ReferenceEquals(existing, scope);
    }

    public TimeSpan GetMinimumInterval(Uri uri)
        => Find(uri)?.Minimum ?? TimeSpan.Zero;

    internal async Task<IDisposable> EnterAsync(Uri uri, TimeSpan userInterval, CancellationToken token)
    {
        var scope = Find(uri);
        if (scope == null) return null;
        await scope.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            TimeSpan remaining;
            lock (scope.Sync)
            {
                ThrowIfBlocked(scope);
                remaining = scope.LastStart is { } last
                    ? (userInterval > scope.Minimum ? userInterval : scope.Minimum) - (_now() - last) : TimeSpan.Zero;
            }
            if (remaining > TimeSpan.Zero) await _wait(remaining, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            lock (scope.Sync)
            {
                ThrowIfBlocked(scope);
                scope.LastStart = _now();
            }
            return new Reservation(scope.Gate);
        }
        catch { scope.Gate.Release(); throw; }
    }

    internal void ObserveResponse(Uri uri, HttpResponseMessage response)
    {
        var scope = Find(uri);
        if (scope == null || (int)response.StatusCode is not (418 or 429)) return;
        var retry = response.Headers.RetryAfter;
        var duration = retry?.Delta ?? (retry?.Date is { } date ? date - _utcNow() : TimeSpan.FromMinutes(30));
        if (duration < scope.Minimum) duration = scope.Minimum;
        // Не держим запрос открытым на весь срок блокировки: новое задание получает объяснение сразу.
        lock (scope.Sync)
        {
            var until = _now() + duration;
            if (until > scope.BlockedUntil) scope.BlockedUntil = until;
            scope.Status = response.StatusCode;
            ThrowIfBlocked(scope);
        }
    }

    private Scope Find(Uri uri) => uri?.IsAbsoluteUri == true && _hosts.TryGetValue(uri.IdnHost, out var scope) ? scope : null;
    private void ThrowIfBlocked(Scope scope)
    {
        var remaining = scope.BlockedUntil - _now();
        if (remaining <= TimeSpan.Zero) return;
        throw new SiteRequestLimitException(scope.Name, scope.Status, remaining);
    }

    private sealed class Scope(string name, TimeSpan minimum)
    {
        public string Name { get; } = name;
        public TimeSpan Minimum { get; } = minimum;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public object Sync { get; } = new();
        public TimeSpan? LastStart;
        public TimeSpan BlockedUntil;
        public HttpStatusCode Status;
    }
    private sealed class Reservation(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
}

/// <summary>Сохраняет исходный код ограничения сайта, включая специфичный для Boovell 418.</summary>
public sealed class SiteRequestLimitException(string site, HttpStatusCode status, TimeSpan retryAfter)
    : HttpRequestException($"{site} временно ограничил запросы (HTTP {(int)status}). " +
        $"Приложение приостановило обращения к сайту и его зеркалам на {Math.Max(1, Math.Ceiling(retryAfter.TotalSeconds)):0} сек. " +
        "Проверьте сообщение сайта в браузере: фактическое ограничение может действовать дольше.", null, status)
{
    public string Site { get; } = site;
    public TimeSpan RetryAfter { get; } = retryAfter;
}
