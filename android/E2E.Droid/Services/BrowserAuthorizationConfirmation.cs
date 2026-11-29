namespace E2E.Droid.Services;

/// <summary>Адрес OAuth остаётся в памяти окна до явного подтверждения пользователя.</summary>
public sealed class BrowserAuthorizationConfirmation(Uri callbackUri)
{
    private Uri _pending;
    private bool _cancelled;
    public bool IsReady => !_cancelled && _pending != null;

    public bool ReceiveCallback(Uri uri)
    {
        if (_cancelled || callbackUri == null || uri is not { IsAbsoluteUri: true, Scheme: "https" }
            || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0
            || !uri.IdnHost.Equals(callbackUri.IdnHost, StringComparison.OrdinalIgnoreCase)
            || uri.Port != callbackUri.Port || uri.AbsolutePath != callbackUri.AbsolutePath) return false;
        _pending = uri;
        return true;
    }

    // State, PKCE, срок действия и личный профиль проверяются прежним адаптером после подтверждения.
    public Uri Confirm()
    {
        if (!IsReady) return null;
        var result = _pending;
        _pending = null;
        return result;
    }

    public void ClearPending() => _pending = null;
    public void Cancel() { _cancelled = true; _pending = null; }
    public override string ToString() => "BrowserAuthorizationConfirmation { данные входа скрыты }";
}
