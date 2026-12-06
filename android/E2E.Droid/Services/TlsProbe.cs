// ============================================================================
// E2E для Android — проверка одного адреса для диагностики: DNS, TLS по политике приложения, ответ сервера
// ----------------------------------------------------------------------------
// [AI-EDITION] Сгенерировано ИИ (Claude, Anthropic) под присмотром человека. Стабильность не гарантируется — см. android/README.md.
// ============================================================================

using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Elib2Ebook.DomainServices.Http;
using Elib2Ebook.DomainServices.Misc;

namespace E2E.Droid.Services;

/// <summary>Что показала проверка адреса (см. <see cref="TlsProbe.ProbeAsync"/>).</summary>
public sealed class TlsProbeResult
{
    /// <summary>Сервер ответил (любой HTTP-статус) и сертификат принят политикой.</summary>
    public bool Ok { get; internal set; }

    /// <summary>HTTP-статус ответа; null, если до ответа сервера не дошло.</summary>
    public int? HttpStatusCode { get; internal set; }

    /// <summary>Ответ отдельной пробы TLS 1.2; не заменяет результат штатного подключения.</summary>
    public int? Tls12HttpStatusCode { get; internal set; }

    /// <summary>Сервер ответил отказом или ошибкой; успешный TLS не означает доступность содержимого.</summary>
    public bool HttpBlocked => HttpStatusCode >= 400;

    /// <summary>Рукопожатие дошло до проверки сертификата.</summary>
    public bool TlsSeen { get; internal set; }

    /// <summary>Сертификат отклонён политикой (а не сеть подвела).</summary>
    public bool TlsRejected { get; internal set; }

    /// <summary>Система цепочку не построила, а политика достроила (мостами Let's Encrypt или встроенными корнями).</summary>
    public bool ChainCompleted { get; internal set; }

    /// <summary>Каким путём принят, если система была против (из CertificatePolicy.Check).</summary>
    public string AcceptedHow { get; internal set; }

    /// <summary>Не открылся по таймауту (а не по ошибке соединения или сертификата).</summary>
    public bool TimedOut { get; internal set; }

    /// <summary>Итог отдельной проверки TCP-соединения, если до TLS не дошло (без прокси); иначе null.</summary>
    public string TcpCheck { get; internal set; }

    /// <summary>TCP-соединение есть, а TLS не прошёл — кандидат на пробу TLS 1.2 (см. DiagnosticsRunner).</summary>
    public bool TcpConnected { get; internal set; }

    public SslPolicyErrors SystemErrors { get; internal set; }

    /// <summary>Итог одной строкой: «HTTP 200 …» или причина неудачи.</summary>
    public string Outcome { get; internal set; }

    /// <summary>Сертификат сайта и присланные им промежуточные — для имитации старого Android.</summary>
    public X509Certificate2 Leaf { get; internal set; }

    public X509Certificate2Collection Sent { get; } = [];

    /// <summary>Строки для журнала: итог, DNS, TLS.</summary>
    public List<string> Lines { get; } = [];
}

/// <summary>
/// Проверка адреса так же, как его увидит ядро: HttpClient с прокси из настроек (или без прокси вовсе) и с той же
/// политикой сертификатов (CertificatePolicy), только без «Не проверять сертификаты». Не зависит от MAUI.
/// </summary>
public static class TlsProbe
{
    public static string DescribeSummary(IEnumerable<TlsProbeResult> source)
    {
        var results = source.ToList();
        return $"итого в штатном режиме: получен HTTP-ответ {results.Count(r => r.Ok)}, из них HTTP >= 400: {results.Count(r => r.HttpBlocked)}, " +
               $"отказ по сертификату {results.Count(r => r.TlsRejected)}, без HTTP-ответа и без отказа по сертификату {results.Count(r => !r.Ok && !r.TlsRejected)}, " +
               $"цепочку достроила политика {results.Count(r => r.ChainCompleted)}; " +
               $"в отдельной пробе TLS 1.2 получен HTTP-ответ {results.Count(r => r.Tls12HttpStatusCode.HasValue)}, " +
               $"из них HTTP >= 400: {results.Count(r => r.Tls12HttpStatusCode >= 400)}";
    }

    /// <param name="url">Адрес; для обхода по IP — https://IP/.</param>
    /// <param name="hostHeader">Настоящее имя сайта в заголовке Host (обход по IP) или null.</param>
    /// <param name="proxy">Прокси из настроек (http://, socks5://…) или пусто.</param>
    /// <param name="protocols">Только эти версии TLS (например, Tls12 — проба для сайтов, где виснет TLS 1.3); None — как у ядра.</param>
    public static async Task<TlsProbeResult> ProbeAsync(Uri url, string hostHeader, string proxy, TimeSpan timeout, CancellationToken ct,
        SslProtocols protocols = SslProtocols.None, FullDiagnosticTrace fullTrace = null)
    {
        fullTrace?.Write("tls.probe.start", System.Text.Json.JsonSerializer.Serialize(new
            { url = url.OriginalString, hostHeader, proxy, timeout_ms = timeout.TotalMilliseconds, protocols = protocols.ToString() }));
        var result = new TlsProbeResult();
        var expected = hostHeader ?? url.IdnHost;
        string dns = null, system = null, chainText = null, verdict = null;

        if (!IPAddress.TryParse(url.IdnHost, out _))
        {
            var dnsTime = Stopwatch.StartNew();
            try
            {
                var addresses = await Dns.GetHostAddressesAsync(url.IdnHost, ct);
                fullTrace?.Write("tls.probe.dns", $"{url.IdnHost}: {string.Join(", ", addresses.Select(address => address.ToString()))}; elapsed_ms={dnsTime.ElapsedMilliseconds}");
                dns = $"{string.Join(", ", addresses.Take(3))}{(addresses.Length > 3 ? ", …" : "")} ({dnsTime.ElapsedMilliseconds} мс)";
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                fullTrace?.Write("tls.probe.dns.error", ex.ToString());
                dns = $"ошибка ({ex.GetBaseException().Message})";
            }
        }

        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            // Как у ядра (BookGetterConfig): без прокси из настроек — вообще без прокси, системный не берётся
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, certificate, chain, errors) =>
            {
                result.TlsSeen = true;
                result.SystemErrors = errors;
                system = CertificatePolicy.DescribeErrors(errors, chain);
                chainText = CertificatePolicy.DescribeChain(certificate, chain);
                if (certificate != null)
                {
                    result.Leaf = X509CertificateLoader.LoadCertificate(certificate.RawData);
                }

                if (chain != null)
                {
                    foreach (var sent in chain.ChainPolicy.ExtraStore)
                    {
                        result.Sent.Add(X509CertificateLoader.LoadCertificate(sent.RawData));
                    }
                }

                string how = null;
                verdict = errors == SslPolicyErrors.None ? null : CertificatePolicy.Check(expected, certificate, chain, errors, out how);
                result.AcceptedHow = how;
                fullTrace?.Write("tls.probe.certificate", System.Text.Json.JsonSerializer.Serialize(new
                {
                    expected,
                    system,
                    chainText,
                    verdict,
                    how,
                    certificate_base64 = certificate == null ? null : Convert.ToBase64String(certificate.RawData)
                }));
                return verdict == null;
            }
        };

        if (protocols != SslProtocols.None)
        {
            handler.SslProtocols = protocols;
        }

        if (!string.IsNullOrWhiteSpace(proxy) && Uri.TryCreate(proxy.Trim(), UriKind.Absolute, out var proxyUri))
        {
            handler.Proxy = new WebProxy(proxyUri);
            handler.UseProxy = true;
        }

        HttpMessageHandler transport = fullTrace == null ? handler
            : new FullDiagnosticHandler(fullTrace, handler.CookieContainer) { InnerHandler = handler };
        using var client = new HttpClient(transport) { Timeout = timeout };
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (hostHeader != null)
        {
            request.Headers.Host = hostHeader;
        }

        request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Linux; Android) E2E-diagnostics");

        var sw = Stopwatch.StartNew();
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            result.Ok = true;
            result.HttpStatusCode = (int)response.StatusCode;
            result.Outcome = (result.TlsSeen ? "TLS прошёл; " : string.Empty) +
                             $"HTTP {result.HttpStatusCode} {response.ReasonPhrase}, HTTP/{response.Version}, {sw.ElapsedMilliseconds} мс" +
                             (response.Headers.Location != null ? $", перенаправляет на {response.Headers.Location}" : "") +
                             (response.Headers.Server.Count > 0 ? $", сервер {response.Headers.Server}" : "") +
                             (result.HttpBlocked ? "; сервер отказал в доступе или вернул ошибку" : string.Empty) +
                             "; этот HTTP-ответ не подтверждает работу загрузчика";
        }
        catch (OperationCanceledException error) when (ct.IsCancellationRequested)
        {
            fullTrace?.Write("tls.probe.cancel", error.ToString());
            throw;
        }
        catch (Exception ex)
        {
            fullTrace?.Write("tls.probe.error", ex.ToString());
            result.TlsRejected = result.TlsSeen && verdict != null;
            // Отмены снаружи не было (её пробросили выше) — значит, сработал таймаут HttpClient
            result.TimedOut = ex is TaskCanceledException;
            result.Outcome = result.TlsRejected
                ? $"ОТКАЗ ПО СЕРТИФИКАТУ: {verdict}"
                : result.TimedOut && result.TlsSeen
                    ? $"TLS прошёл, но сервер не ответил за {sw.ElapsedMilliseconds / 1000} с — перегружен или очень медленный"
                    : $"не открылся за {sw.ElapsedMilliseconds} мс: {Describe(ex)}";

            // До TLS не дошло: проверяем голое TCP-соединение — сайт недоступен или соединение есть, а дальше тишина
            if (!result.TlsSeen && string.IsNullOrWhiteSpace(proxy))
            {
                (result.TcpConnected, result.TcpCheck) = await CheckTcpAsync(url, ct);
            }
        }

        result.ChainCompleted = result.Ok && result.SystemErrors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors);
        var marker = !result.Ok ? "FAIL" : result.HttpBlocked ? "warn" : "ok";
        result.Lines.Add($"[{marker}] {url.IdnHost}{(hostHeader != null ? $" (Host: {hostHeader})" : "")} — {result.Outcome}");
        if (dns != null)
        {
            result.Lines.Add($"      DNS: {dns}");
        }

        if (result.TcpCheck != null)
        {
            result.Lines.Add($"      TCP: {result.TcpCheck}");
        }

        result.Lines.Add(result.TlsSeen
            ? $"      TLS: система — {system}; " +
              (verdict != null ? $"отклонён: {verdict}"
                  : result.SystemErrors == SslPolicyErrors.None ? "принят"
                  : $"принят: {result.AcceptedHow}") +
              $"; цепочка: {chainText}"
            : "      TLS: до проверки сертификата не дошло");
        fullTrace?.Write("tls.probe.result", string.Join(Environment.NewLine, result.Lines));
        return result;
    }

    /// <summary>Подставной (самоподписанный) сертификат на имя сайта. null — политика его ПРИНЯЛА (так быть не должно).</summary>
    public static string CheckForgedRejected(string host)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        using var forged = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(30));
        // Цепочку не строим: на Android нельзя X509Chain с пустым набором своих корней. Система бы ответила
        // ChainErrors — ровно это и отдаём политике: пусть попробует мосты и встроенные корни
        return CertificatePolicy.Check(host, forged, null, SslPolicyErrors.RemoteCertificateChainErrors);
    }

    /// <summary>
    /// Голое TCP-соединение с портом сайта (10 с). Соединение есть, а TLS и ответа нет — похоже на блокировку по
    /// содержимому (DPI) или зависший сервер; соединения нет — сайт выключен или адрес заблокирован целиком.
    /// </summary>
    private static async Task<(bool Connected, string Text)> CheckTcpAsync(Uri url, CancellationToken ct)
    {
        var port = url.IsDefaultPort ? 443 : url.Port;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var sw = Stopwatch.StartNew();
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            await tcp.ConnectAsync(url.IdnHost, port, timeout.Token);
            return (true, $"соединение с портом {port} есть ({sw.ElapsedMilliseconds} мс), но TLS и ответа нет — похоже на блокировку или зависший сервер");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, $"соединение с портом {port} не устанавливается за 10 с — сайт недоступен из этой сети");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return (false, $"соединения с портом {port} нет: {Describe(ex)}");
        }
    }

    /// <summary>Исключение со всеми вложенными: тип и сообщение каждого.</summary>
    public static string Describe(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e != null && parts.Count < 5; e = e.InnerException)
        {
            parts.Add($"{e.GetType().Name}: {e.Message}");
        }

        return string.Join(" → ", parts);
    }
}
