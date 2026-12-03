namespace E2E.Droid.Services;

/// <summary>Только признаки сети: без IP, имён Wi-Fi, адресов прокси и данных входа.</summary>
public sealed record NetworkSnapshot(string Transport, bool? Connected, bool? Internet,
    bool? Validated, bool? CaptivePortal, bool? Metered, bool? Vpn, string PrivateDns, string Proxy)
{
    public static NetworkSnapshot Unknown { get; } = new("не удалось определить", null, null,
        null, null, null, null, "не удалось определить", "не удалось определить");

    public string Describe() => $"подключение={State(Connected)}; транспорт={Transport}; " +
        $"internet={State(Internet)}; validated={State(Validated)}; captive_portal={State(CaptivePortal)}; " +
        $"тарифицируемая={State(Metered)}; VPN={Vpn switch { true => "обнаружен в сети приложения", false => "не обнаружен в сети приложения", _ => "не удалось определить" }}; " +
        $"Private DNS={PrivateDns}; системный прокси={Proxy}";

    private static string State(bool? value) => value switch { true => "да", false => "нет", _ => "не удалось определить" };
}

/// <summary>Подписка живёт ровно столько, сколько запуск. Одинаковые изменения не раздувают журнал.</summary>
public sealed class NetworkDiagnostics : IDisposable
{
    private readonly IPlatformServices _platform;
    private readonly Action<string> _write;
    private readonly Action<string> _writePrivate;
    private readonly object _sync = new();
    private IDisposable _subscription;
    private string _previous;
    private bool _disposed;

    public NetworkDiagnostics(IPlatformServices platform, Action<string> write, Action<string> writePrivate = null)
    {
        _platform = platform;
        _write = write;
        _writePrivate = writePrivate;
        Write("старт", false);
        try { _subscription = platform.ObserveNetwork(() => Write("изменение", true)); }
        catch { SafeWrite("Сеть: наблюдение изменений недоступно"); }
    }

    private void Write(string reason, bool onlyChanged)
    {
        lock (_sync)
        {
            if (_disposed) return;
            if (_writePrivate != null)
            {
                try { _writePrivate($"Сеть ({reason}, {DateTimeOffset.UtcNow:O}): {_platform.DescribePrivateNetwork()}"); }
                catch { /* Приватная запись не влияет на сеть и обычный журнал. */ }
            }
            var description = Read(_platform);
            if (onlyChanged && description == _previous) return;
            _previous = description;
            SafeWrite($"Сеть ({reason}, {DateTimeOffset.UtcNow:O}): {description}");
        }
    }

    public static void WriteSnapshot(IPlatformServices platform, Action<string> write, string reason)
    {
        try { write($"Сеть ({reason}, {DateTimeOffset.UtcNow:O}): {Read(platform)}"); }
        catch { /* Ошибка диагностического вывода не должна ломать скачивание. */ }
    }

    private static string Read(IPlatformServices platform)
    {
        try { return (platform.DescribeNetwork() ?? NetworkSnapshot.Unknown).Describe(); }
        catch { return NetworkSnapshot.Unknown.Describe(); }
    }

    private void SafeWrite(string text)
    {
        try { _write(text); }
        catch { /* Уведомление Android может прийти во время закрытия журнала. */ }
    }

    public void Dispose()
    {
        IDisposable subscription;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            subscription = _subscription;
            _subscription = null;
        }
        try { subscription?.Dispose(); }
        catch { /* Сеть могла исчезнуть перед снятием подписки. */ }
    }
}
