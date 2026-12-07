using System.Net;
using System.Net.Http.Headers;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;

namespace Elib2Ebook.DomainServices.Tests.Configs;

public class SiteRequestPolicyTests
{
    [Theory]
    [InlineData("https://unknown.example", "https://unknown.example", 60)]
    [InlineData("https://sapi.litnet.com", "https://superapi.litnet.com", 60)]
    [InlineData("https://api.cdnlibs.org", "https://ranobelib.me", 60)]
    [InlineData("https://hapi.hentaicdn.org", "https://v2.slashlib.me", 60)]
    [InlineData("https://v2.slashlib.me", "https://hapi.hentaicdn.org", 60)]
    [InlineData("https://api.litres.ru", "https://www.litres.ru", 60)]
    public async Task Any429StopsFollowingJobsAndKnownApiPartners(string original, string partner, int seconds)
    {
        var clock = new Clock();
        var policy = clock.Policy();
        var sent = 0;
        using var first = Client(clock, policy, 0, _ => { sent++; return Response(429); });
        var error = await Assert.ThrowsAsync<SiteRequestLimitException>(() => first.GetHtmlDocWithTriesAsync(new Uri(original)));
        Assert.Equal(TimeSpan.FromSeconds(seconds), error.RetryAfter);
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        using var second = Client(clock, policy, 0, _ => { sent++; return Response(200); });
        await Assert.ThrowsAsync<SiteRequestLimitException>(() => second.GetAsync(partner));
        Assert.Equal(1, sent);
        // Похожее имя и посторонний CDN не наследуют ограничение.
        using var unrelated = await second.GetAsync("https://sapi.litnet.com.unrelated.example");
        using var cdn = await second.GetAsync("https://img.cdnlibs.org");
        Assert.Equal(3, sent);
        clock.Now += TimeSpan.FromSeconds(seconds);
        using var resumed = await second.GetAsync(partner);
        Assert.Equal(4, sent);
    }

    [Fact]
    public async Task SlashLibApiSharesIntervalsWithItsFamilyButNotOtherHosts()
    {
        var clock = new Clock();
        var policy = clock.Policy();
        var starts = new List<TimeSpan>();
        // Разные клиенты: проверяется общая политика, а не локальный интервал одного RequestPacer.
        async Task SendFromNewClient(string host)
        {
            using var client = Client(clock, policy, 5, _ => { starts.Add(clock.Now); return Response(200); });
            using var response = await client.GetAsync("https://" + host);
        }

        await SendFromNewClient("hapi.hentaicdn.org");
        await SendFromNewClient("v2.slashlib.me");
        foreach (var host in new[] { "hapi.hentaicdn.org.unrelated.example", "img.hentaicdn.org", "litnet.com" })
            await SendFromNewClient(host);
        await SendFromNewClient("api.cdnlibs.org");
        Assert.Equal(new[] { 0, 5, 5, 5, 5, 10 }.Select(seconds => TimeSpan.FromSeconds(seconds)), starts);

        using var limiting = Client(clock, policy, 0, _ => Response(429));
        await Assert.ThrowsAsync<SiteRequestLimitException>(() => limiting.GetAsync("https://hapi.hentaicdn.org"));
        foreach (var host in new[] { "hapi.hentaicdn.org.unrelated.example", "img.hentaicdn.org", "litnet.com" })
            await SendFromNewClient(host);
        using var blocked = Client(clock, policy, 0, _ => throw new InvalidOperationException("HTTP не должен отправляться"));
        await Assert.ThrowsAsync<SiteRequestLimitException>(() => blocked.GetAsync("https://api.cdnlibs.org"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateMirrorRegistrationPreservesAlreadyObservedCooldown(bool mirrorBlocked)
    {
        var clock = new Clock();
        var policy = clock.Policy();
        var original = new Uri("https://original.example");
        var mirror = new Uri("https://mirror.example");
        // Оба scope уже существуют до регистрации — обычная гонка запуска/смены зеркала.
        policy.GetMinimumInterval(original);
        policy.GetMinimumInterval(mirror);
        using var first = Client(clock, policy, 0, _ => Response(429));
        await Assert.ThrowsAsync<SiteRequestLimitException>(() => first.GetAsync(mirrorBlocked ? mirror : original));
        Assert.True(policy.RegisterSiteAlias(original, mirror));
        Assert.False(policy.RegisterSiteAlias(new Uri("https://another.example"), mirror));
        Assert.False(policy.RegisterSiteAlias(original, new Uri("https://litnet.com")));
        using var next = Client(clock, policy, 0, _ => throw new InvalidOperationException("HTTP не должен отправляться"));
        await Assert.ThrowsAsync<SiteRequestLimitException>(() => next.GetAsync(original));
        await Assert.ThrowsAsync<SiteRequestLimitException>(() => next.GetAsync(mirror));
        // Отдельный экземпляр политики не наследует состояние предыдущей проверки.
        using var isolated = Client(clock, clock.Policy(), 0, _ => Response(200));
        using var response = await isolated.GetAsync(original);
    }

    [Fact]
    public async Task MirrorMergedWhileRequestWaitsRechecksCooldownBeforeSending()
    {
        var clock = new Clock();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var policy = new SiteRequestPolicy(() => clock.Now, async (delay, ct) =>
        {
            waiting.TrySetResult();
            await release.Task.WaitAsync(ct);
            clock.Now += delay;
        }, () => clock.Utc);
        var sent = 0;
        using var initial = Client(clock, policy, 0, _ => { sent++; return Response(200); });
        using var first = await initial.GetAsync("https://mirror.example/a");
        using var next = Client(clock, policy, 15, _ => { sent++; return Response(200); });
        var pending = next.GetAsync("https://mirror.example/b");
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var limiting = Response(429);
        Assert.Throws<SiteRequestLimitException>(() => clock.Pacer(policy, 0)
            .ObserveResponse(new Uri("https://original.example"), limiting));
        Assert.True(policy.RegisterSiteAlias(new Uri("https://original.example"), new Uri("https://mirror.example")));
        release.SetResult();
        var error = await Assert.ThrowsAsync<SiteRequestLimitException>(() => pending);
        Assert.Equal(TimeSpan.FromSeconds(45), error.RetryAfter);
        Assert.Equal(1, sent);
    }

    [Fact]
    public async Task GenericRetryAfterDateOverridesFallbackWithoutBeingShortened()
    {
        var clock = new Clock();
        using var client = Client(clock, clock.Policy(), 0, _ =>
        {
            var response = Response(429);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(clock.Utc.AddHours(2));
            return response;
        });
        var error = await Assert.ThrowsAsync<SiteRequestLimitException>(() => client.GetAsync("https://new.example"));
        Assert.Equal(TimeSpan.FromHours(2), error.RetryAfter);
    }

    [Theory]
    [InlineData(-300)]
    [InlineData(300)]
    public async Task AbsoluteRetryAfterUsesServerClockWhenPhoneClockDiffers(int serverOffsetSeconds)
    {
        var clock = new Clock();
        var policy = clock.Policy();
        using var limited = Client(clock, policy, 0, _ =>
        {
            var response = Response(429);
            response.Headers.Date = clock.Utc.AddSeconds(serverOffsetSeconds);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(response.Headers.Date.Value.AddSeconds(60));
            return response;
        });
        var error = await Assert.ThrowsAsync<SiteRequestLimitException>(() => limited.GetAsync("https://clock.example/a"));
        Assert.Equal(TimeSpan.FromSeconds(60), error.RetryAfter);

        var sent = 0;
        using var following = Client(clock, policy, 0, _ => { sent++; return Response(200); });
        clock.Now += TimeSpan.FromSeconds(59);
        var stillBlocked = await Assert.ThrowsAsync<SiteRequestLimitException>(() => following.GetAsync("https://clock.example/b"));
        Assert.Equal(TimeSpan.FromSeconds(1), stillBlocked.RetryAfter);
        Assert.Equal(0, sent);
        clock.Now += TimeSpan.FromSeconds(1);
        using var result = await following.GetAsync("https://clock.example/b");
        Assert.Equal(1, sent);
    }

    [Fact]
    public async Task BoovellFloorSurvivesNewJobsAndExplicitMirrorAndPreservesLongerUserDelay()
    {
        var clock = new Clock();
        var policy = clock.Policy();
        Assert.True(policy.RegisterSiteAlias(new Uri("https://boovell.ru"), new Uri("https://mirror.example")));
        var starts = new List<TimeSpan>();
        using var first = Client(clock, policy, 0, _ => { starts.Add(clock.Now); return Response(200); });
        using var second = Client(clock, policy, 20, _ => { starts.Add(clock.Now); return Response(200); });
        using var third = Client(clock, policy, 0, _ => { starts.Add(clock.Now); return Response(200); });
        using var a = await first.GetAsync("https://boovell.ru/a");
        using var b = await second.GetAsync("https://mirror.example/b");
        using var c = await third.GetAsync("https://www.boovell.ru/c");
        Assert.Equal(new[] { TimeSpan.Zero, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(35) }, starts);
    }

    [Fact]
    public async Task MinimumDoesNotDelayUnrelatedHostsOrSimilarlyNamedDomains()
    {
        var clock = new Clock();
        using var client = Client(clock, clock.Policy(), 0, _ => Response(200));
        foreach (var host in new[] { "other.example", "boovell.ru.attacker.example", "notboovell.ru" })
        {
            using var a = await client.GetAsync($"https://{host}/1");
            using var b = await client.GetAsync($"https://{host}/2");
        }
        Assert.Equal(TimeSpan.Zero, clock.Now);
    }

    [Theory]
    [InlineData(418)]
    [InlineData(429)]
    public async Task RestrictionKeepsOriginalStatusStopsFollowingRequestsAndNewJobsUntilRetryAfter(int status)
    {
        var clock = new Clock();
        var policy = clock.Policy();
        policy.RegisterSiteAlias(new Uri("https://boovell.ru"), new Uri("https://mirror.example"));
        var sent = 0;
        using var first = Client(clock, policy, 0, _ =>
        {
            sent++;
            var response = Response(status);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
            return response;
        });
        var error = await Assert.ThrowsAsync<SiteRequestLimitException>(() => first.GetHtmlDocWithTriesAsync(new Uri("https://boovell.ru/a")));
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(120), error.RetryAfter);
        using var second = Client(clock, policy, 0, _ => { sent++; return Response(200); });
        clock.Now += TimeSpan.FromSeconds(30);
        var repeated = await Assert.ThrowsAsync<SiteRequestLimitException>(() => second.GetAsync("https://mirror.example/a"));
        Assert.Equal(TimeSpan.FromSeconds(90), repeated.RetryAfter);
        Assert.Equal(1, sent);
        clock.Now += TimeSpan.FromSeconds(90);
        using var response = await second.GetAsync("https://mirror.example/a");
        Assert.Equal(2, sent);
    }

    [Fact]
    public async Task DateRetryAfterAndMissingHeaderBothProduceBoundedCooldown()
    {
        var clock = new Clock();
        var policy = clock.Policy();
        using var first = Client(clock, policy, 0, _ =>
        {
            var response = Response(418);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(clock.Utc.AddMinutes(3));
            return response;
        });
        var error = await Assert.ThrowsAsync<SiteRequestLimitException>(() => first.GetAsync("https://boovell.ru/a"));
        Assert.Equal(TimeSpan.FromMinutes(3), error.RetryAfter);
        using var other = Client(clock, clock.Policy(), 0, _ => Response(418));
        error = await Assert.ThrowsAsync<SiteRequestLimitException>(() => other.GetAsync("https://boovell.ru/a"));
        Assert.Equal(TimeSpan.FromMinutes(30), error.RetryAfter);
    }

    [Fact]
    public async Task Unrelated418IsNotMisclassifiedAsBoovellRestriction()
    {
        var clock = new Clock();
        using var client = Client(clock, clock.Policy(), 0, _ => Response(418));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetHtmlDocWithTriesAsync(new Uri("https://other.example/a")));
        Assert.Equal((HttpStatusCode)418, error.StatusCode);
    }

    [Fact]
    public async Task CancellingSiteWaitDoesNotSendAndReleasesBothGates()
    {
        var clock = new Clock();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = true;
        var policy = new SiteRequestPolicy(() => clock.Now, async (delay, token) =>
        {
            if (hold)
            {
                waiting.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            clock.Now += delay;
        });
        var sent = 0;
        using var client = Client(clock, policy, 0, _ => { sent++; return Response(200); });
        using var first = await client.GetAsync("https://boovell.ru/a");
        using var cancellation = new CancellationTokenSource();
        var pending = client.GetAsync("https://boovell.ru/b", cancellation.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(1, sent);
        hold = false;
        using var third = await client.GetAsync("https://boovell.ru/c").WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, sent);
    }

    [Fact]
    public async Task ParallelJobsDispatchAtSharedIntervalsWithoutWaitingForResponses()
    {
        var clock = new Clock();
        var policy = clock.Policy();
        var starts = new List<TimeSpan>();
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken token)
        {
            starts.Add(clock.Now);
            if (starts.Count == 3) allStarted.SetResult();
            await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            return Response(200);
        }
        using var first = new HttpClient(new RequestPolicyHandler(clock.Pacer(policy, 0), null, new Handler(Send)));
        using var second = new HttpClient(new RequestPolicyHandler(clock.Pacer(policy, 0), null, new Handler(Send)));
        var responses = await Task.WhenAll(first.GetAsync("https://boovell.ru/a"), second.GetAsync("https://boovell.ru/b"), first.GetAsync("https://boovell.ru/c"));
        foreach (var response in responses) response.Dispose();
        Assert.Equal(new[] { TimeSpan.Zero, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30) }, starts);
    }

    private static HttpResponseMessage Response(int status) => new((HttpStatusCode)status) { Content = new StringContent("<p>Ответ</p>") };
    private static HttpClient Client(Clock clock, SiteRequestPolicy policy, int seconds, Func<HttpRequestMessage, HttpResponseMessage> send)
        => new(new RequestPolicyHandler(clock.Pacer(policy, seconds), null, new Handler((request, _) => Task.FromResult(send(request)))));
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }
    private sealed class Clock
    {
        public TimeSpan Now;
        public DateTimeOffset Utc => new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero) + Now;
        public Task Wait(TimeSpan delay, CancellationToken token) { token.ThrowIfCancellationRequested(); Now += delay; return Task.CompletedTask; }
        public SiteRequestPolicy Policy() => new(() => Now, Wait, () => Utc);
        public RequestPacer Pacer(SiteRequestPolicy policy, int seconds) => new(() => TimeSpan.FromSeconds(seconds), () => Now, Wait, policy);
    }
}
