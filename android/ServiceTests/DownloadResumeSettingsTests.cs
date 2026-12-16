using System.Reflection;
using E2E.Droid.Services;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Misc;
using Microsoft.Extensions.Logging.Abstractions;

namespace ServiceTests;

public class DownloadResumeSettingsTests
{
    [Fact]
    public async Task UpgradeAndNewManagerKeepCompletedTextDespiteLegacyDisabledSetting()
    {
        var previous = Preferences.Default;
        var previousCache = FileSystem.CacheDirectory;
        var previousData = FileSystem.AppDataDirectory;
        var root = Path.Combine(Path.GetTempPath(), "resume-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            Preferences.Default = new MemoryPreferences();
            Preferences.Default.Set("ResumeDownloads", false);
            FileSystem.CacheDirectory = Path.Combine(root, "cache");
            FileSystem.AppDataDirectory = Path.Combine(root, "data");
            var book = new Uri("https://tl.rulate.ru/book/1");
            var legacy = Path.Combine(FileSystem.CacheDirectory, "chapter-cache");
            await new ChapterTextCache(legacy, NullLogger.Instance).WriteAsync(book, "1", null, "глава до обновления");
            var settings = new AppSettings();
            var manager = new DownloadManager(settings, null, null, null, null);
            var method = typeof(DownloadManager).GetMethod("BuildOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var request = new DownloadRequest { Urls = ["https://tl.rulate.ru/book/1"] };
            var firstWork = Path.Combine(FileSystem.CacheDirectory, "jobs", "first");
            var retryWork = Path.Combine(FileSystem.CacheDirectory, "jobs", "retry");
            var first = (Options)method.Invoke(manager, [request, request.Urls[0], firstWork])!;
            await ChapterTextCache.MigrateAsync(legacy, first.ChapterCachePath, NullLogger.Instance);
            Directory.Delete(FileSystem.CacheDirectory, true);
            var newManager = new DownloadManager(new AppSettings(), null, null, null, null);
            var retry = (Options)method.Invoke(newManager, [request, request.Urls[0], retryWork])!;

            Assert.Equal(Path.Combine(FileSystem.AppDataDirectory, "chapter-cache"), retry.ChapterCachePath);
            Assert.Equal("глава до обновления", await new ChapterTextCache(retry.ChapterCachePath, NullLogger.Instance).ReadAsync(book, "1", null));
            Assert.Equal(first.ChapterCachePath, retry.ChapterCachePath);
            Assert.Equal(Path.Combine(FileSystem.AppDataDirectory, "auth-cache"), retry.AuthCachePath);
            Assert.Equal(first.AuthCachePath, retry.AuthCachePath);
            Assert.True(Path.IsPathFullyQualified(retry.AuthCachePath));
            Assert.False(retry.AuthCachePath.StartsWith(FileSystem.CacheDirectory, StringComparison.Ordinal));
            Assert.False(first.ChapterCachePath.StartsWith(firstWork, StringComparison.Ordinal));
            Assert.False(retry.ChapterCachePath.StartsWith(retryWork, StringComparison.Ordinal));
            Assert.NotEqual(first.TempPath, retry.TempPath);
            Assert.False(Preferences.Default.Get("ResumeDownloads", true));
            Assert.Null(new Options().ChapterCachePath);
            Assert.Null(new Options().AuthCachePath);
        }
        finally
        {
            Preferences.Default = previous;
            FileSystem.CacheDirectory = previousCache;
            FileSystem.AppDataDirectory = previousData;
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SeparateCoverSettingReachesCoreAndRetryKeepsPreviousJobFilesSeparate(bool cover)
    {
        var previous = Preferences.Default;
        var previousCache = FileSystem.CacheDirectory;
        var previousData = FileSystem.AppDataDirectory;
        var root = Path.Combine(Path.GetTempPath(), "cover-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            Preferences.Default = new MemoryPreferences();
            FileSystem.CacheDirectory = Path.Combine(root, "cache");
            FileSystem.AppDataDirectory = Path.Combine(root, "data");
            var settings = new AppSettings { Cover = cover, Additional = true };
            var manager = new DownloadManager(settings, null, null, null, null);
            var method = typeof(DownloadManager).GetMethod("BuildOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var request = new DownloadRequest { Urls = ["https://tl.rulate.ru/book/1"], Formats = ["epub", "fb2"] };
            var old = (Options)method.Invoke(manager, [request, request.Urls[0], Path.Combine(root, "old")])!;
            Directory.CreateDirectory(old.SavePath);
            File.WriteAllText(Path.Combine(old.SavePath, "Book_cover.png"), "старая обложка");
            var retry = (Options)method.Invoke(manager, [request, request.Urls[0], Path.Combine(root, "retry")])!;

            Assert.Equal(cover, retry.Cover);
            Assert.True(retry.Additional);
            Assert.False(retry.NoImage);
            Assert.Equal(new[] { "epub", "fb2" }, retry.Format);
            Assert.NotEqual(old.SavePath, retry.SavePath);
            Assert.False(Directory.Exists(retry.SavePath));
            Assert.True(File.Exists(Path.Combine(old.SavePath, "Book_cover.png")));
        }
        finally
        {
            Preferences.Default = previous;
            FileSystem.CacheDirectory = previousCache;
            FileSystem.AppDataDirectory = previousData;
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void SimpleEpubUsesCurrentSavedSettingOnRetryAndOnlyForEpub()
    {
        var previous = Preferences.Default;
        var previousData = FileSystem.AppDataDirectory;
        try
        {
            Preferences.Default = new MemoryPreferences();
            FileSystem.AppDataDirectory = Path.Combine(Path.GetTempPath(), "epub-settings-" + Guid.NewGuid().ToString("N"));
            const string url = "https://tl.rulate.ru/book/1";
            var settings = new AppSettings();
            var manager = new DownloadManager(settings, null, null, null, null);
            var method = typeof(DownloadManager).GetMethod("BuildOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Options Build(DownloadRequest request) => (Options)method.Invoke(manager, [request, url, FileSystem.AppDataDirectory])!;
            var initial = new DownloadRequest { Urls = [url], Formats = ["epub"] };
            Assert.False(Build(initial).SimpleEpub);

            var record = new BookRecord { Url = url, Formats = ["epub", "fb2"] };
            var retry = DownloadRequest.FromHistory(record, "fb2");
            settings.SimpleEpub = true;
            Assert.True(new AppSettings().SimpleEpub);
            Assert.True(Build(initial).SimpleEpub);
            var options = Build(retry);
            Assert.True(options.SimpleEpub);
            Assert.False(options.NoImage);
            Assert.Equal(record.Formats, options.Format);
            Assert.False(Build(new DownloadRequest { Urls = [url], Formats = ["fb2", "txt"] }).SimpleEpub);

            settings.SimpleEpub = false;
            Assert.False(Build(retry).SimpleEpub);
        }
        finally
        {
            Preferences.Default = previous;
            FileSystem.AppDataDirectory = previousData;
        }
    }

    private sealed class MemoryPreferences : IPreferences
    {
        private readonly Dictionary<string, object> _values = [];
        public T Get<T>(string key, T fallback, string sharedName = null) => _values.TryGetValue(key, out var value) ? (T)value : fallback;
        public void Set<T>(string key, T value, string sharedName = null) => _values[key] = value;
    }
}
