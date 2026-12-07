using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Misc;
using Elib2Ebook.DomainServices.Http;
using Elib2Ebook.DomainServices.Misc.TempFolder;
using FlareSolverrSharp;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.DomainServices.Configs;

public class BookGetterConfig : IDisposable
{
    public readonly ILogger Logger;

    private readonly RequestPacer _pacer;
    private readonly List<HttpClient> _additionalClients = [];
    private HttpClient _optionalImageClient;
    private readonly CookieContainer _anonymousMirrorCookies = new();
    private BrowserSessionState _browserSessionState;
    private FullDiagnosticTrace _fullTrace;
    private int _mirrorMetadataResponses;
    public SiteMirrorRoute MirrorRoute { get; private set; }
    public int MirrorMetadataResponses => Volatile.Read(ref _mirrorMetadataResponses);

    /// <summary>
    /// Проверка сертификата сервера для всех запросов ядра. По умолчанию принимает любой сертификат (как раньше);
    /// приложение может подставить свою политику (так делает Android-версия, см. android/E2E.Droid).
    /// </summary>
    public static Func<HttpRequestMessage, X509Certificate2, X509Chain, SslPolicyErrors, bool> ServerCertificateValidator { get; set; } = (_, _, _, _) => true;

    public HttpClient Client { get; private set; }

    // Та же цепочка транспорта/паузы/cookie, но без внешнего таймера HttpClient,
    // который считает ожидание очереди. Сетевой бюджет картинки задаёт RequestPolicyHandler.
    internal HttpClient OptionalImageClient => _optionalImageClient ?? Client;

    public Options Options { get; }

    /// <summary>Отмена для поддерживающих её загрузчиков и операций постоянного кэша.</summary>
    public CancellationToken CancellationToken { get; set; }

    /// <summary>Проверка размера выбранного диапазона до загрузки глав. По умолчанию ограничений нет.</summary>
    public Action<int> ValidateSelectedChapterCount { get; set; }

    public CookieContainer CookieContainer { get; }

    /// <summary>Снимок cookie того же задания для ручной CAPTCHA; соседние origin и зеркала не допускаются.</summary>
    public IReadOnlyList<Cookie> GetBrowserChallengeCookies(Uri origin)
    {
        ValidateChallengeOrigin(origin);
        var state = GetBrowserSessionState();
        return state == null ? BrowserChallengeCookies.Snapshot(CookieContainer, origin) : state.GetChallengeCookies(origin);
    }

    /// <summary>После ручной проверки обновляет cookie в прежнем Client, не меняя сохранённый аккаунт.</summary>
    public void ApplyBrowserChallengeCookies(Uri origin, IReadOnlyList<Cookie> cookies)
    {
        ValidateChallengeOrigin(origin);
        var state = GetBrowserSessionState();
        if (state != null) state.ApplyChallengeCookies(origin, cookies);
        else BrowserChallengeCookies.Replace(CookieContainer, origin, BrowserChallengeCookies.ValidateAndCopy(origin, cookies));
    }

    private void ValidateChallengeOrigin(Uri origin)
    {
        BrowserChallengeCookies.ValidateOrigin(origin);
        // Пока ручное продолжение реализовано только для Jaomix. Новый провайдер подключается явно.
        if (origin.IdnHost != "jaomix.ru" || MirrorRoute != null)
            throw new InvalidOperationException("Ручная проверка для этого сайта или зеркала не поддерживается.");
    }

    /// <summary>Cookie браузера для точного origin и пути; не раскрывает jar другим сайтам/зеркалам.</summary>
    public string GetBrowserCookie(Uri uri, string name) => GetBrowserSessionState()?.GetCookie(uri, name);

    /// <summary>Обновляет заголовок после ответа сайта только в уже разрешённом origin текущего задания.</summary>
    public void SetBrowserHeader(Uri uri, string name, string value)
    {
        var state = GetBrowserSessionState() ?? throw new InvalidOperationException("Браузерный сеанс не выбран.");
        state.SetHeader(uri, name, value);
    }

    /// <summary>Подтверждённый обмен cookie сайта на Bearer его API; произвольные origin не разрешаются.</summary>
    public void SetBrowserApiHeader(Uri siteOrigin, Uri apiOrigin, string name, string value)
    {
        var state = GetBrowserSessionState() ?? throw new InvalidOperationException("Браузерный сеанс не выбран.");
        state.SetApiHeader(siteOrigin, apiOrigin, name, value);
    }

    public bool HasCredentials => !string.IsNullOrWhiteSpace(Options.Login) && !string.IsNullOrWhiteSpace(Options.Password);

    public TempFolder TempFolder { get; }

    public BookGetterConfig(Options options, HttpClient client, CookieContainer cookieContainer, TempFolder tempFolder, ILogger logger,
        SiteRequestPolicy siteRequestPolicy = null)
    {
        Logger = logger;
        _pacer = new RequestPacer(options, siteRequestPolicy);
        Client = client;
        DownloadDiagnostics.Register(client, logger);
        CookieContainer = cookieContainer;
        Options = options;
        TempFolder = tempFolder;
    }

    public void Dispose()
    {
        _optionalImageClient?.Dispose();
        foreach (var client in _additionalClients) client.Dispose();
        Client?.Dispose();
        TempFolder?.Dispose();
    }

    public static BookGetterConfig GetDefault(Options options, ILogger logger, SiteMirrorRoute mirrorRoute = null, FullDiagnosticTrace fullTrace = null,
        SiteRequestPolicy siteRequestPolicy = null)
    {
        var config = new BookGetterConfig(options, null, new CookieContainer(), TempFolderFactory.Create(options.TempPath), logger, siteRequestPolicy);
        config.MirrorRoute = mirrorRoute;
        if (mirrorRoute != null)
            (siteRequestPolicy ?? SiteRequestPolicy.Shared).RegisterSiteAlias(mirrorRoute.CanonicalOrigin, mirrorRoute.MirrorOrigin);
        config._fullTrace = fullTrace;
        config.Client = config.CreateClientCore(initializeOptionalImages: true);
        return config;
    }

    /// <summary>Клиент с отдельными заголовками, но общей паузой, cookie, прокси и проверкой сертификатов.</summary>
    public HttpClient CreateAdditionalClient()
    {
        var client = CreateClientCore();
        _additionalClients.Add(client);
        return client;
    }

    private HttpClient CreateClientCore(bool initializeOptionalImages = false)
    {
        var options = Options;
        var browserState = GetBrowserSessionState();
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip |
                                     DecompressionMethods.Deflate |
                                     DecompressionMethods.Brotli,
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (request, certificate, chain, errors) => ServerCertificateValidator(request, certificate, chain, errors),
            CookieContainer = MirrorRoute is { TrustCredentials: false } ? _anonymousMirrorCookies : CookieContainer,
            UseCookies = browserState == null,
            Proxy = null,
            UseProxy = false
        };

        if (!string.IsNullOrEmpty(options.Proxy))
        {
            handler.Proxy = new WebProxy(options.Proxy.AsUri());
            handler.UseProxy = true;
        }

        HttpMessageHandler transport = handler;
        if (_fullTrace != null)
            transport = new FullDiagnosticHandler(_fullTrace, handler.UseCookies ? handler.CookieContainer : null) { InnerHandler = transport };
        transport = new CredentialHeaderScopeHandler(options) { InnerHandler = transport };
        if (_browserSessionState != null) transport = new BrowserSessionHandler(_browserSessionState) { InnerHandler = transport };
        if (MirrorRoute != null) transport = new MirrorRoutingHandler(MirrorRoute, Logger, response =>
        {
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType is
                "text/html" or "application/xhtml+xml" or "application/json" or "text/json")
                Interlocked.Increment(ref _mirrorMetadataResponses);
        }) { InnerHandler = transport };
        var policyHandler = new RequestPolicyHandler(_pacer, Logger, transport, RequestTimeoutSettings.FromOptions(options));

        HttpMessageHandler pipeline = policyHandler;
        if (!string.IsNullOrWhiteSpace(options.Flare))
        {
            var chandler = new ClearanceHandler(options.Flare)
            {
                MaxTimeout = options.Timeout * 1000, InnerHandler = policyHandler
            };

            if (!string.IsNullOrEmpty(options.Proxy))
            {
                chandler.ProxyUrl = options.Proxy;
            }

            pipeline = chandler;
        }

        var client = new HttpClient(pipeline);

        // Внешний таймер HttpClient включает очередь и обрывает долгие файлы даже
        // при постоянном прогрессе. Сетевые этапы ограничивает RequestPolicyHandler.
        client.Timeout = Timeout.InfiniteTimeSpan;
        DownloadDiagnostics.Register(client, Logger);

        if (initializeOptionalImages)
        {
            // Основной Client владеет handler; картинкам не нужен второй connection pool
            // и отдельный pacer. Закрытие вспомогательного клиента не закрывает общий транспорт.
            _optionalImageClient = new HttpClient(pipeline, disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            DownloadDiagnostics.Register(_optionalImageClient, Logger);
        }

        return client;
    }

    private BrowserSessionState GetBrowserSessionState()
    {
        if (_browserSessionState != null) return _browserSessionState;
        var snapshot = BrowserSiteSession.FromSiteAuthSession(Options.SiteSession);
        if (snapshot == null) return null;
        _browserSessionState = new BrowserSessionState(snapshot, CookieContainer, MirrorRoute is not { TrustCredentials: false });
        // Доверие к зеркалу не расширяет origin браузерного сеанса. Предупреждаем
        // один раз на задание, но не блокируем публичные страницы и отдельный API.
        if (MirrorRoute is { TrustCredentials: true } mirror &&
            HasCredentialsFor(mirror.CanonicalOrigin) && !HasCredentialsFor(mirror.MirrorOrigin))
            Logger?.LogWarning("Браузерный вход в {Site} не действует на зеркале {Mirror}. " +
                "Закрытые главы на зеркале могут быть недоступны. Чтобы использовать этот вход на основном сайте, отключите зеркало.",
                mirror.CanonicalOrigin.IdnHost, mirror.MirrorOrigin.IdnHost);
        return _browserSessionState;

        bool HasCredentialsFor(Uri origin) => snapshot.Scopes.Any(scope =>
            SiteMirrorRoute.SameOrigin(new Uri(scope.Origin), origin) &&
            (!string.IsNullOrEmpty(scope.Cookie) || scope.Headers.Count > 0));
    }
}
