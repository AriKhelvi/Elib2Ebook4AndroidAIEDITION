// ============================================================================
// E2E для Android — поиск загрузчика сайта по ссылке (замена GetterFactory ядра для Android)
// ----------------------------------------------------------------------------
// [AI-EDITION] Сгенерировано ИИ (Claude, Anthropic) под присмотром человека. Стабильность не гарантируется — см. android/README.md.
// ============================================================================

using System.Reflection;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;

namespace E2E.Droid.Services;

/// <summary>
/// Аналог GetterFactory из ядра. Тот ищет сборки сайтов через deps.json или папку с dll,
/// а на Android сборки лежат внутри APK — поэтому грузим их по списку имён, известному на этапе сборки.
/// </summary>
public static class GetterResolver
{
    private static readonly object Sync = new();
    private static IReadOnlyList<Type> _getterTypes;
    private static IEnumerable<string> _assemblyNames = [];

    public static void Configure(IEnumerable<string> assemblyNames)
    {
        lock (Sync)
        {
            _assemblyNames = assemblyNames.ToArray();
            _getterTypes = null;
            _probes = null;
        }
    }

    public static IReadOnlyList<Type> GetterTypes
    {
        get
        {
            lock (Sync)
            {
                return _getterTypes ??= LoadGetterTypes();
            }
        }
    }

    private static List<Type> LoadGetterTypes()
    {
        var assemblies = new HashSet<Assembly>(AppDomain.CurrentDomain.GetAssemblies());
        foreach (var name in _assemblyNames)
        {
            try
            {
                assemblies.Add(Assembly.Load(new AssemblyName(name)));
            }
            catch
            {
                // сборка сайта не загрузилась — остальные сайты продолжат работать
            }
        }

        return assemblies
            .SelectMany(a =>
            {
                try
                {
                    return a.GetTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    return ex.Types.Where(t => t != null);
                }
                catch
                {
                    return [];
                }
            })
            .Where(t => t is { IsClass: true, IsAbstract: false } && t.IsSubclassOf(typeof(GetterBase)))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();
    }

    private static IReadOnlyList<GetterBase> _probes;

    /// <summary>
    /// Есть ли в этой сборке загрузчик для ссылки — для подсказки «сайт не поддерживается» прямо при вставке.
    /// Загрузчики создаются с пустым конфигом: их конструкторы только запоминают его, сеть не трогается.
    /// </summary>
    public static bool IsSupported(Uri url)
    {
        url = SiteMirrorRegistry.Shared.Canonicalize(url);
        if (IsSeriesUrl(url)) return false;
        return Probes().Any(p =>
        {
            try { return p.IsSameUrl(url); }
            catch { return false; }
        });
    }

    private static IReadOnlyList<GetterBase> Probes()
    {
        lock (Sync)
        {
            if (_probes == null)
            {
                var config = new BookGetterConfig(new Options(), null, null, null, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
                var probes = new List<GetterBase>();
                foreach (var type in GetterTypes)
                {
                    try
                    {
                        probes.Add((GetterBase)Activator.CreateInstance(type, config)!);
                    }
                    catch
                    {
                        // загрузчик с нестандартным конструктором — для подсказки не важен
                    }
                }

                _probes = probes;
            }
            return _probes;
        }
    }

    /// <summary>Отдельная возможность: страницу серии нельзя принимать за книгу в обычном Create.</summary>
    public static bool CanGetSeries(Uri url) => MatchesSeries(url, false);

    public static bool IsSeriesUrl(Uri url) => MatchesSeries(url, true);

    private static bool MatchesSeries(Uri url, bool directSeries)
    {
        if (!SafeSeriesAddress(url)) return false;
        url = SiteMirrorRegistry.Shared.Canonicalize(url);
        using var config = new BookGetterConfig(new Options(), null, null, null,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        return Probes().Any(getter =>
        {
            try
            {
                var provider = BookSeriesProviders.Create(getter, config);
                return provider?.CanGetSeries(url) == true && (!directSeries || provider.IsSeriesUrl(url));
            }
            catch { return false; }
        });
    }

    public static (GetterBase Getter, IBookSeriesProvider Provider) CreateSeriesProvider(BookGetterConfig config, Uri url)
    {
        if (!SafeSeriesAddress(url)) throw new ArgumentException("Некорректная ссылка на книгу или серию.");
        url = SiteMirrorRegistry.Shared.Canonicalize(url);
        foreach (var type in GetterTypes)
        {
            GetterBase getter;
            try { getter = (GetterBase)Activator.CreateInstance(type, config)!; }
            catch { continue; }
            var provider = BookSeriesProviders.Create(getter, config);
            if (provider?.CanGetSeries(url) == true) return (getter, provider);
            // Как и в Create, чужой getter не Dispose: он владеет общим config.
        }
        throw new ArgumentException("Для этой ссылки поиск книжных серий пока не поддерживается.");
    }

    private static bool SafeSeriesAddress(Uri url)
        => url is { IsAbsoluteUri: true, IsDefaultPort: true } && string.IsNullOrEmpty(url.UserInfo) &&
           url.Scheme is "http" or "https";

    public static GetterBase Create(BookGetterConfig config, Uri url)
    {
        url = SiteMirrorRegistry.Shared.Canonicalize(url);
        if (IsSeriesUrl(url)) throw new ArgumentException("Это страница серии. Сначала выберите книги для скачивания.");
        // Неподошедшие геттеры не диспозим: GetterBase.Dispose() освобождает общий BookGetterConfig
        foreach (var type in GetterTypes)
        {
            var getter = (GetterBase)Activator.CreateInstance(type, config)!;
            if (getter.IsSameUrl(url))
            {
                return getter;
            }
        }

        throw new ArgumentException($"Сайт {url.Host} не поддерживается");
    }

    /// <summary>Основной сайт загрузчика: его зеркала делят ограничение запросов в одном запуске.</summary>
    internal static string SiteHost(Uri url)
    {
        var host = CredentialHost(url);
        // Общий API не делает хранилища входов и cookies разных доменов взаимозаменяемыми.
        return host == "mangalib.org" ? "mangalib.me" : host;
    }

    /// <summary>Точный ключ входа загрузчика. Пользовательское зеркало использует исходный сайт.</summary>
    internal static string CredentialHost(Uri url)
    {
        url = SiteMirrorRegistry.Shared.Canonicalize(url);
        var site = url;
        try
        {
            // Только распознаём ссылку: Init/Authorize/Get не вызываются, сетевых запросов нет.
            using var config = new BookGetterConfig(new Options(), null, null, null,
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            var getter = Create(config, url);
            if (typeof(GetterBase).GetProperty("SystemUrl", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?.GetValue(getter) is Uri systemUrl)
                site = systemUrl;
        }
        catch
        {
            // Неподдерживаемый адрес или загрузчик с нестандартным конструктором: сравниваем сам домен.
        }
        var host = site.IdnHost.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
        return host;
    }

    public static Uri CanonicalSite(Uri url)
    {
        url = SiteMirrorRegistry.Shared.Canonicalize(url);
        using var config = new BookGetterConfig(new Options(), null, null, null,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var property = typeof(GetterBase).GetProperty("SystemUrl", BindingFlags.Instance | BindingFlags.NonPublic)!;
        // Корень сайта может не распознаваться IsSameUrl: например, Яндекс разделяет книги,
        // аудиокниги и комиксы по пути. Для настроек достаточно объявленного SystemUrl.
        Uri exactOrigin = null;
        foreach (var type in GetterTypes)
        {
            try
            {
                var getter = (GetterBase)Activator.CreateInstance(type, config)!;
                if (property.GetValue(getter) is not Uri site) continue;
                if (getter.IsSameUrl(url)) return site;
                if (SiteMirrorRoute.SameOrigin(url, site)) exactOrigin ??= site;
            }
            catch { /* Загрузчик с нестандартным конструктором не доступен в списке сайтов. */ }
        }
        return exactOrigin ?? throw new ArgumentException($"В этой сборке нет загрузчика сайта {url.Host}.");
    }

    /// <summary>Фиксируется при старте задания, чтобы дальнейшая смена активного зеркала не меняла загрузку.</summary>
    public static SiteMirrorRoute ResolveMirror(Uri url)
    {
        var direct = SiteMirrorRegistry.Shared.Resolve(url);
        if (direct != null) return direct;
        try
        {
            var route = SiteMirrorRegistry.Shared.Resolve(CanonicalSite(url));
            return route == null ? null : new SiteMirrorRoute(url, route.CanonicalOrigin, route.MirrorOrigin, route.TrustCredentials);
        }
        catch (ArgumentException) { return null; }
    }
}
