namespace E2E.Droid.Services;

/// <summary>Android WebView использует общую cookie jar: два окна не должны менять её одновременно.</summary>
public static class BrowserInteractionGate
{
    private static int _open;
    public static IDisposable Enter()
    {
        if (Interlocked.CompareExchange(ref _open, 1, 0) != 0)
            throw new InvalidOperationException("Уже открыто другое окно сайта. Закройте его и повторите проверку.");
        return new Lease();
    }
    private sealed class Lease : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Interlocked.Exchange(ref _open, 0);
        }
    }
}
