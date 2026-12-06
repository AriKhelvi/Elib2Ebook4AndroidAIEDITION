using E2E.Droid.Services;

namespace ServiceTests;

public sealed class NetworkDiagnosticsTests
{
    [Fact]
    public void PrivateNetworkDetailsAreReadOnlyForExplicitPrivateWriter()
    {
        var platform = new NetworkPlatform();
        var normal = new List<string>();
        var privateEntries = new List<string>();
        using (var ordinary = new NetworkDiagnostics(platform, normal.Add))
            Assert.Equal(0, platform.PrivateReads);
        using (var full = new NetworkDiagnostics(platform, normal.Add, privateEntries.Add))
        {
            platform.Signal();
            Assert.Equal(2, platform.PrivateReads);
            Assert.All(privateEntries, line => Assert.Contains("private-IP-DNS-route", line));
        }
        Assert.DoesNotContain(normal, line => line.Contains("private-IP-DNS-route"));
    }

    [Fact]
    public void RunLogsInitialNetworkChangesAndStopsObservingOnDispose()
    {
        var platform = new NetworkPlatform();
        var entries = new List<string>();
        var observer = new NetworkDiagnostics(platform, entries.Add);
        Assert.Contains("Сеть (старт", Assert.Single(entries));
        platform.Signal();
        Assert.Single(entries);
        platform.Snapshot = platform.Snapshot with { Vpn = true, Transport = "VPN, Wi-Fi" };
        platform.Signal();
        Assert.Equal(2, entries.Count);
        Assert.Contains("VPN=обнаружен в сети приложения", entries[1]);
        observer.Dispose();
        observer.Dispose();
        platform.Snapshot = NetworkSnapshot.Unknown;
        platform.Signal();
        Assert.Equal(2, entries.Count);
        Assert.Equal(1, platform.UnsubscribeCalls);
    }

    [Fact]
    public void ErrorSnapshotIsRecordedEvenIfNetworkHasNotChanged()
    {
        var platform = new NetworkPlatform();
        var entries = new List<string>();
        using var observer = new NetworkDiagnostics(platform, entries.Add);
        NetworkDiagnostics.WriteSnapshot(platform, entries.Add, "ошибка скачивания");
        Assert.Equal(2, entries.Count);
        Assert.Contains("Сеть (ошибка скачивания", entries[1]);
    }

    [Fact]
    public void MissingNetworkAccessIsUnknownAndDoesNotLeakPlatformError()
    {
        var platform = new NetworkPlatform { FailRead = true, FailObserve = true };
        var entries = new List<string>();
        using var observer = new NetworkDiagnostics(platform, entries.Add);
        Assert.Equal(2, entries.Count);
        Assert.Contains("VPN=не удалось определить", entries[0]);
        Assert.DoesNotContain(entries, line => line.Contains("private-device-data"));
        Assert.Contains("наблюдение изменений недоступно", entries[1]);
        Assert.Contains("VPN=не обнаружен в сети приложения", new NetworkPlatform().Snapshot.Describe());
    }

    [Fact]
    public void BrokenLogWriterDoesNotBreakDownloadOrNetworkCallback()
    {
        var platform = new NetworkPlatform();
        using var observer = new NetworkDiagnostics(platform, _ => throw new IOException());
        platform.Snapshot = NetworkSnapshot.Unknown;
        platform.Signal();
        NetworkDiagnostics.WriteSnapshot(platform, _ => throw new IOException(), "ошибка скачивания");
    }

    private sealed class NetworkPlatform : IPlatformServices
    {
        public NetworkSnapshot Snapshot = new("Wi-Fi", true, true, true, false, false, false, "выключен", "нет");
        public bool FailRead, FailObserve;
        public int UnsubscribeCalls;
        public int PrivateReads;
        private Action _changed;
        public void Signal() => _changed?.Invoke();
        public NetworkSnapshot DescribeNetwork() => FailRead ? throw new InvalidOperationException("private-device-data") : Snapshot;
        public string DescribePrivateNetwork() { PrivateReads++; return "private-IP-DNS-route"; }
        public IDisposable ObserveNetwork(Action changed)
        {
            if (FailObserve) throw new InvalidOperationException("private-device-data");
            _changed = changed;
            return new Subscription(() => UnsubscribeCalls++);
        }
        private sealed class Subscription(Action dispose) : IDisposable { public void Dispose() => dispose(); }
        public string AppVersion => "test";
        public string BuildNumber => "1";
        public bool IsInForeground => true;
        public bool SupportsDynamicColor => false;
        public bool IsBackgroundWorkRunning => true;
        public bool IsIgnoringBatteryOptimizations => true;
        public Task RequestNotificationPermissionAsync() => Task.CompletedTask;
        public void StartBackgroundWork(string text) { }
        public void UpdateBackgroundWork(string text) { }
        public void StopBackgroundWork() { }
        public void NotifyFinished(string title, string text) { }
        public void ApplyTheme(bool dark, string background) { }
        public IReadOnlyDictionary<string, string> GetDynamicColorScheme(bool dark) => null;
        public string SaveThumbnail(byte[] image, string path) => null;
        public IReadOnlyList<KeyValuePair<string, string>> DescribeDevice() => [];
        public Task<bool> RequestIgnoreBatteryOptimizationsAsync() => Task.FromResult(true);
    }
}
