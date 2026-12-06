using System.Net;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.Litnet;

namespace E2E.Droid.Services;

/// <summary>Сеанс задания привязан к одному аккаунту, включая обновление токена.</summary>
internal sealed class LitnetAccountSessionProvider(CredentialStore accounts, string accountId,
    Func<HttpClient> clientFactory, Func<DateTimeOffset> utcNow) : ILitnetSessionProvider
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LitnetOAuthSession _pending;
    private SiteSession _pendingPrevious;
    private DateTimeOffset _retryAt;
    private HttpStatusCode? _failureStatus;
    private string _failureToken, _invalidToken;
    public string AccountId => accountId;

    public async Task<BrowserAuthSession> GetAsync(string rejectedToken, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var account = await accounts.GetAccountAsync("litnet.com", accountId);
            if (account == null)
                throw new InvalidOperationException("Аккаунт Litnet для этого скачивания удалён. Выберите аккаунт и запустите скачивание заново.");
            if (account.Credential.Session?.Kind != "litnet" || string.IsNullOrWhiteSpace(account.Credential.Session.AccessToken))
                throw new InvalidOperationException("Сеанс выбранного аккаунта Litnet истёк. Войдите в него заново.");
            if (_pending != null && account.Credential.Session != _pendingPrevious) _pending = null;
            var current = _pending == null ? LitnetAuthService.FromSiteSession(account.Credential.Session)
                : await Persist(account, _pending);
            if (current.AccessToken == _invalidToken)
                throw new InvalidOperationException("Сеанс выбранного аккаунта Litnet истёк. Войдите в него заново.");
            if (rejectedToken != null && rejectedToken != current.AccessToken || rejectedToken == null
                && (current.ExpiresAtUtc == null || current.ExpiresAtUtc > utcNow().AddSeconds(60)))
                return new(current.AccessToken, current.DeviceId);
            if (current.AccessToken == _failureToken && utcNow() < _retryAt)
                throw new HttpRequestException($"Litnet временно отклонил обновление входа (HTTP {(int)_failureStatus}). Повторите позже.", null, _failureStatus);
            LitnetOAuthSession refreshed;
            try
            {
                using var client = clientFactory();
                refreshed = await LitnetOAuth.RefreshAsync(client, current, cancellationToken);
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
            {
                _invalidToken = current.AccessToken;
                await accounts.ReplaceSessionAsync("litnet.com", accountId, account.Credential.Session, new("litnet", null));
                throw new InvalidOperationException("Сеанс выбранного аккаунта Litnet истёк. Войдите в него заново.");
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                _retryAt = utcNow().AddMinutes(1);
                _failureStatus = error.StatusCode;
                _failureToken = current.AccessToken;
                throw;
            }
            _pending = refreshed;
            _pendingPrevious = account.Credential.Session;
            var saved = await Persist(account, refreshed);
            return new(saved.AccessToken, saved.DeviceId);
        }
        finally { _gate.Release(); }
    }

    private async Task<LitnetOAuthSession> Persist(SiteAccount account, LitnetOAuthSession session)
    {
        var saved = await accounts.ReplaceSessionAsync("litnet.com", accountId, _pendingPrevious,
            LitnetAuthService.ToSiteSession(session));
        if (saved == null)
            throw new LitnetAuthStorageException("Обновлённый вход Litnet не удалось сохранить. Повторите после разблокировки устройства.");
        _pending = null;
        return LitnetAuthService.FromSiteSession(saved.Credential.Session);
    }
}
