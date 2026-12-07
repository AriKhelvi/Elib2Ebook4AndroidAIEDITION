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
    private readonly Dictionary<string, Scope> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();

    // В жалобе 418 возникал уже при 5–10 с. 15 с — консервативный минимум,
    // а не обещание обойти лимиты сайта. Более длинная пользовательская пауза сохраняется.
    public SiteRequestPolicy(Func<TimeSpan> now = null,
        Func<TimeSpan, CancellationToken, Task> wait = null, Func<DateTimeOffset> utcNow = null)
    {
        _now = now ?? (() => Stopwatch.GetElapsedTime(0));
        _wait = wait ?? ((delay, token) => Task.Delay(delay, token));
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        AddKnownSite(TimeSpan.FromSeconds(15), "boovell.ru", "www.boovell.ru");
        // Только связи, явно используемые загрузчиками. CDN изображений сюда не входит:
        // общий CDN не доказывает, что у разных сайтов один лимит запросов.
        AddKnownSite(TimeSpan.Zero, "litnet.com", "www.litnet.com", "sapi.litnet.com", "superapi.litnet.com", "api.litnet.com");
        AddKnownSite(TimeSpan.Zero, "author.today", "api.author.today");
        AddKnownSite(TimeSpan.Zero, "litres.ru", "www.litres.ru", "api.litres.ru");
        AddKnownSite(TimeSpan.Zero, "boosty.to", "api.boosty.to");
        AddKnownSite(TimeSpan.Zero, "topotoon.ru", "www.topotoon.ru", "backend.topotoon.ru");
        AddKnownSite(TimeSpan.Zero, "fanfics.me", "www.fanfics.me");
        AddKnownSite(TimeSpan.Zero, "neobook.org", "api.neobook.org");
        AddKnownSite(TimeSpan.Zero, "renovels.org", "api.renovels.org");
        AddKnownSite(TimeSpan.Zero, "bookriver.ru", "api.bookriver.ru");
        AddKnownSite(TimeSpan.Zero, "bookstab.ru", "api.bookstab.ru");
        AddKnownSite(TimeSpan.Zero, "dark-novels.ru", "api.dark-novels.ru");
        AddKnownSite(TimeSpan.Zero, "books.yandex.ru", "api.bookmate.ru");
        AddKnownSite(TimeSpan.Zero, "mangalib.me", "mangalib.org", "ranobelib.me", "hentailib.me", "v2.slashlib.me", "api.cdnlibs.org", "hapi.hentaicdn.org");
    }

    /// <summary>Регистрация уже выбранного владельцем зеркала; сама по себе не разрешает передачу учётных данных.</summary>
    public bool RegisterSiteAlias(Uri site, Uri alias)
    {
        if (!IsHttp(site) || !IsHttp(alias)) return false;
        lock (_sync)
        {
            var scope = FindLocked(site);
            var existing = FindLocked(alias);
            if (ReferenceEquals(existing, scope)) return true;
            // Уже закреплённый сайт/чужое зеркало нельзя молча перепривязать.
            if (existing.Owner != null) return false;
            scope.Owner ??= site.IdnHost;
            scope.Minimum = TimeSpan.FromTicks(Math.Max(scope.Minimum.Ticks, existing.Minimum.Ticks));
            if (existing.LastStart > scope.LastStart || scope.LastStart == null) scope.LastStart = existing.LastStart;
            if (existing.BlockedUntil > scope.BlockedUntil)
            {
                scope.BlockedUntil = existing.BlockedUntil;
                scope.Status = existing.Status;
            }
            // Ранее созданный динамический scope остаётся ссылкой на новый корень:
            // ожидающие запросы увидят объединение после ожидания своего старого gate.
            existing.Parent = scope;
            return true;
        }
    }

    public TimeSpan GetMinimumInterval(Uri uri)
    {
        lock (_sync) return IsHttp(uri) ? FindLocked(uri).Minimum : TimeSpan.Zero;
    }

    internal void ThrowIfBlocked(Uri uri)
    {
        lock (_sync) { if (IsHttp(uri)) ThrowIfBlocked(FindLocked(uri)); }
    }

    internal async Task<IDisposable> EnterAsync(Uri uri, TimeSpan userInterval, CancellationToken token)
    {
        if (!IsHttp(uri)) return null;
        while (true)
        {
            Scope scope;
            lock (_sync) { scope = FindLocked(uri); ThrowIfBlocked(scope); }
            await scope.Gate.WaitAsync(token).ConfigureAwait(false);
            var reserved = false;
            try
            {
                TimeSpan remaining;
                lock (_sync)
                {
                    if (scope.Parent != null) continue;
                    ThrowIfBlocked(scope);
                    remaining = scope.LastStart is { } last
                        ? (userInterval > scope.Minimum ? userInterval : scope.Minimum) - (_now() - last) : TimeSpan.Zero;
                }
                if (remaining > TimeSpan.Zero) await _wait(remaining, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                lock (_sync)
                {
                    if (scope.Parent != null) continue;
                    ThrowIfBlocked(scope);
                    scope.LastStart = _now();
                }
                reserved = true;
                return new Reservation(scope.Gate);
            }
            finally { if (!reserved) scope.Gate.Release(); }
        }
    }

    internal void ObserveResponse(Uri uri, HttpResponseMessage response)
    {
        if (!IsHttp(uri) || (int)response.StatusCode is not (418 or 429)) return;
        lock (_sync)
        {
            var scope = FindLocked(uri);
            var boovell = scope.Owner == "boovell.ru";
            if ((int)response.StatusCode == 418 && !boovell) return;
            var retry = response.Headers.RetryAfter;
            // Без указания сервера обычному сайту даём минуту; 30 минут — только
            // прежняя консервативная политика Boovell. Нулевой/прошедший срок не создаёт цикл.
            // HTTP-date относится к часам сервера. Сдвиг часов телефона не должен
            // сокращать минутную паузу до секунды или растягивать её на часы.
            var duration = retry?.Delta ?? (retry?.Date is { } date ? date - (response.Headers.Date ?? _utcNow())
                : boovell ? TimeSpan.FromMinutes(30) : TimeSpan.FromSeconds(60));
            var minimum = scope.Minimum > TimeSpan.Zero ? scope.Minimum : TimeSpan.FromSeconds(1);
            if (duration < minimum) duration = minimum;
            var now = _now();
            var until = duration.Ticks > TimeSpan.MaxValue.Ticks - now.Ticks ? TimeSpan.MaxValue : now + duration;
            if (until > scope.BlockedUntil) scope.BlockedUntil = until;
            scope.Status = response.StatusCode;
            ThrowIfBlocked(scope);
        }
    }

    private static bool IsHttp(Uri uri) => uri?.IsAbsoluteUri == true && uri.Scheme is "http" or "https";
    private Scope FindLocked(Uri uri)
    {
        if (!_hosts.TryGetValue(uri.IdnHost, out var scope)) _hosts[uri.IdnHost] = scope = new Scope(uri.IdnHost, TimeSpan.Zero);
        while (scope.Parent != null) scope = scope.Parent;
        return scope;
    }
    private void AddKnownSite(TimeSpan minimum, params string[] hosts)
    {
        var scope = new Scope(hosts[0], minimum) { Owner = hosts[0] };
        foreach (var host in hosts) _hosts[host] = scope;
    }
    private void ThrowIfBlocked(Scope scope)
    {
        var remaining = scope.BlockedUntil - _now();
        if (remaining <= TimeSpan.Zero) return;
        throw new SiteRequestLimitException(scope.Name, scope.Status, remaining);
    }

    private sealed class Scope(string name, TimeSpan minimum)
    {
        public string Name { get; } = name;
        public TimeSpan Minimum = minimum;
        public string Owner;
        public Scope Parent;
        public SemaphoreSlim Gate { get; } = new(1, 1);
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
