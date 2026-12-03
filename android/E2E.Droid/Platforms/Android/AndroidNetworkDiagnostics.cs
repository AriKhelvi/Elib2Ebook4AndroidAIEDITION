using Android.Content;
using Android.Net;
using E2E.Droid.Services;

namespace E2E.Droid;

internal static class AndroidNetworkDiagnostics
{
    public static string ReadPrivate(Context context)
    {
        try
        {
            if (context.GetSystemService(Context.ConnectivityService) is not ConnectivityManager manager)
                return "ConnectivityManager недоступен";
            using var network = manager.ActiveNetwork;
            if (network == null) return "Нет активной сети";
            using var capabilities = manager.GetNetworkCapabilities(network);
            using var links = manager.GetLinkProperties(network);
            // LinkProperties содержит доступные приложению IP/DNS/маршруты/MTU/прокси;
            // NetworkCapabilities — транспорт, VPN и сетевые ограничения. Только приватный архив.
            return $"network={network}\ncapabilities={capabilities}\nlinks={links}";
        }
        catch (Exception error) { return error.ToString(); }
    }

    public static NetworkSnapshot Read(Context context)
    {
        try
        {
            if (context.GetSystemService(Context.ConnectivityService) is not ConnectivityManager manager)
                return NetworkSnapshot.Unknown;
            using var network = manager.ActiveNetwork;
            if (network == null)
                return NetworkSnapshot.Unknown with { Connected = false, Transport = "нет активной сети" };
            using var capabilities = manager.GetNetworkCapabilities(network);
            using var links = manager.GetLinkProperties(network);
            if (capabilities == null)
                return NetworkSnapshot.Unknown with { Connected = true };
            var transports = new List<string>();
            foreach (var (kind, label) in new[]
                     { (TransportType.Wifi, "Wi-Fi"), (TransportType.Cellular, "мобильная"),
                       (TransportType.Ethernet, "Ethernet"), (TransportType.Vpn, "VPN"),
                       (TransportType.Bluetooth, "Bluetooth") })
                if (capabilities.HasTransport(kind)) transports.Add(label);
            var dns = links == null || !OperatingSystem.IsAndroidVersionAtLeast(28)
                ? "не удалось определить"
                : links.IsPrivateDnsActive ? "активен" : "не активен";
            var proxy = links?.HttpProxy;
            var proxyKind = links == null ? "не удалось определить" : proxy == null ? "нет"
                : string.IsNullOrEmpty(proxy.Host) ? "PAC" : "HTTP";
            return new NetworkSnapshot(transports.Count == 0 ? "другой" : string.Join(",", transports),
                true, capabilities.HasCapability(NetCapability.Internet),
                capabilities.HasCapability(NetCapability.Validated), capabilities.HasCapability(NetCapability.CaptivePortal),
                !capabilities.HasCapability(NetCapability.NotMetered), capabilities.HasTransport(TransportType.Vpn), dns, proxyKind);
        }
        catch { return NetworkSnapshot.Unknown; }
    }

    public static IDisposable Observe(Context context, Action changed)
    {
        if (context.GetSystemService(Context.ConnectivityService) is not ConnectivityManager manager)
            return null;
        var callback = new Callback(changed);
        manager.RegisterDefaultNetworkCallback(callback);
        return new Subscription(manager, callback);
    }

    private sealed class Callback(Action changed) : ConnectivityManager.NetworkCallback
    {
        private void Changed() { try { changed(); } catch { } }
        public override void OnAvailable(Network network) => Changed();
        public override void OnLost(Network network) => Changed();
        public override void OnCapabilitiesChanged(Network network, NetworkCapabilities capabilities) => Changed();
        public override void OnLinkPropertiesChanged(Network network, LinkProperties properties) => Changed();
    }

    private sealed class Subscription(ConnectivityManager manager, Callback callback) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { manager.UnregisterNetworkCallback(callback); }
            finally { callback.Dispose(); }
        }
    }
}
