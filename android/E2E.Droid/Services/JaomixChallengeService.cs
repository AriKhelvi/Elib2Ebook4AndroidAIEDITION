using System.Net;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.ExternalServices.Jaomix;

namespace E2E.Droid.Services;

public interface IJaomixChallengeBrowser
{
    /// <summary>null означает ручную отмену, cookies относятся только к текущему заданию.</summary>
    Task<IReadOnlyList<Cookie>> ResolveAsync(JaomixCaptchaChallenge challenge, IReadOnlyList<Cookie> cookies, CancellationToken ct);
}

public sealed record JaomixChallengePrompt(Guid Id, string ChapterTitle, int Attempt, bool BrowserOpen, string Error);

/// <summary>Ожидание пользователя без новой очереди и без изменения CredentialStore.</summary>
public sealed class JaomixChallengeService(IJaomixChallengeBrowser browser)
{
    private readonly object _gate = new();
    private Pending _pending;
    public event Action Changed;
    public JaomixChallengePrompt Current { get { lock (_gate) return _pending?.Prompt; } }

    public void ConfigureGetter(GetterBase getter, BookGetterConfig config)
    {
        if (getter is not JaomixGetter jaomix) return;
        var origin = new Uri("https://jaomix.ru/");
        jaomix.ResolveCaptchaAsync = (challenge, ct) => WaitForResolutionAsync(challenge,
            () => config.GetBrowserChallengeCookies(origin), cookies => config.ApplyBrowserChallengeCookies(origin, cookies), ct);
    }

    private sealed class Pending(JaomixCaptchaChallenge challenge, Func<IReadOnlyList<Cookie>> read,
        Action<IReadOnlyList<Cookie>> apply, CancellationToken ct) : IDisposable
    {
        public JaomixCaptchaChallenge Challenge { get; } = challenge;
        public Func<IReadOnlyList<Cookie>> Read { get; } = read;
        public Action<IReadOnlyList<Cookie>> Apply { get; } = apply;
        public CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(ct);
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public JaomixChallengePrompt Prompt { get; set; } = new(challenge.Id, challenge.ChapterTitle, challenge.Attempt, false, null);
        public void Dispose() { Cancellation.Cancel(); Cancellation.Dispose(); }
    }

    public async Task<bool> WaitForResolutionAsync(JaomixCaptchaChallenge challenge, Func<IReadOnlyList<Cookie>> read,
        Action<IReadOnlyList<Cookie>> apply, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var pending = new Pending(challenge, read, apply, ct);
        lock (_gate)
        {
            if (_pending != null) throw new InvalidOperationException("Уже ожидается ручная проверка Jaomix другого задания.");
            _pending = pending;
        }
        try
        {
            Changed?.Invoke();
            return await pending.Completion.Task.WaitAsync(ct);
        }
        finally
        {
            lock (_gate) { if (ReferenceEquals(_pending, pending)) _pending = null; }
            Changed?.Invoke();
        }
    }

    public async Task OpenAsync(Guid id)
    {
        Pending pending;
        lock (_gate)
        {
            pending = _pending;
            if (pending?.Challenge.Id != id || pending.Prompt.BrowserOpen || pending.Completion.Task.IsCompleted) return;
            pending.Prompt = pending.Prompt with { BrowserOpen = true, Error = null };
        }
        Changed?.Invoke();
        try
        {
            var cookies = pending.Read();
            var updated = await browser.ResolveAsync(pending.Challenge, cookies, pending.Cancellation.Token);
            lock (_gate)
            {
                // Поздний результат закрытого окна не может попасть в следующее задание/аккаунт.
                if (!ReferenceEquals(_pending, pending) || pending.Completion.Task.IsCompleted
                    || pending.Cancellation.IsCancellationRequested) return;
                if (updated != null) pending.Apply(updated);
                pending.Completion.TrySetResult(updated != null);
            }
        }
        catch (OperationCanceledException)
        {
            lock (_gate) if (ReferenceEquals(_pending, pending)) pending.Completion.TrySetResult(false);
        }
        catch (Exception)
        {
            // Не показываем exception: в сообщении стороннего браузера могут оказаться cookies.
            lock (_gate) if (ReferenceEquals(_pending, pending) && !pending.Completion.Task.IsCompleted)
                pending.Prompt = pending.Prompt with { Error = "Проверка не завершена. Окно входа должно быть закрыто, а выбранный вход Jaomix должен совпадать с сеансом браузера. При смене аккаунта отмените загрузку и начните её заново." };
        }
        finally
        {
            lock (_gate) if (ReferenceEquals(_pending, pending)) pending.Prompt = pending.Prompt with { BrowserOpen = false };
            Changed?.Invoke();
        }
    }

    public void Cancel(Guid id)
    {
        lock (_gate)
        {
            if (_pending?.Challenge.Id != id) return;
            _pending.Completion.TrySetResult(false);
            _pending.Cancellation.Cancel();
        }
        Changed?.Invoke();
    }
}
