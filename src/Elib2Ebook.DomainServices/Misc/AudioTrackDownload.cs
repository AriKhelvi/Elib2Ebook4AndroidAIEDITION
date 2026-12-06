using System.Net;
using System.Net.Http.Headers;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Extensions;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.DomainServices.Misc;

/// <summary>Восстанавливает только текущую дорожку, не повторяя готовые части аудиокниги.</summary>
internal static class AudioTrackDownload
{
    private const int Attempts = 3;

    public static async Task<TempFile> DownloadAsync(HttpClient client, Uri uri, string directory, string name,
        CancellationToken ct, TimeSpan? readTimeout, long? expectedBytes, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(uri);
        if (expectedBytes is <= 0) throw new ArgumentOutOfRangeException(nameof(expectedBytes));
        if (string.IsNullOrEmpty(name) || Path.GetFileName(name) != name)
            throw new ArgumentException("Недопустимое имя временного аудиофайла.", nameof(name));
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        if (File.Exists(Path.Combine(directory, name)))
            throw new IOException("Временный аудиофайл уже существует.");

        TempFile file = null;
        long written = 0;
        long? total = expectedBytes;
        EntityValidator validator = null;
        var completed = false;
        var buffer = new byte[64 * 1024];
        try
        {
            for (var attempt = 1; attempt <= Attempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                // Без длины и валидатора безопасность склейки подтвердить нельзя.
                var resume = written > 0 && total > written && validator != null;
                logger?.LogInformation("Аудиотрек: попытка {Attempt}/{Attempts}, продолжение с {Bytes} байт", attempt, Attempts, resume ? written : 0);
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.AcceptEncoding.ParseAdd("identity");
                if (resume)
                {
                    request.Headers.Range = new RangeHeaderValue(written, null);
                    request.Headers.IfRange = validator.ToIfRange();
                }

                try
                {
                    using var response = await NetworkAsync(
                        () => client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct), ct);
                    // Ошибки доступа и ограничения сайта не являются поводом повторять запрос.
                    response.EnsureDownloadSuccess();
                    ValidateMedia(response);
                    if (response.StatusCode == HttpStatusCode.PartialContent)
                    {
                        ValidateContinuation(response, resume, written, total, validator, uri);
                    }
                    else if (response.StatusCode == HttpStatusCode.OK)
                    {
                        if (response.Content.Headers.ContentRange != null)
                            throw InvalidRange();
                        var responseBytes = response.Content.Headers.ContentLength;
                        if (expectedBytes.HasValue && responseBytes.HasValue && expectedBytes != responseBytes)
                            throw new InvalidOperationException("Размер аудиотрека не совпадает с полным плейлистом. Неполный ZIP не будет сохранён.");
                        // Сервер мог проигнорировать Range или заменить файл. Полный ответ всегда пишется с начала.
                        if (resume) logger?.LogInformation("Аудиосервер вернул полный файл: текущий аудиотрек загружается с начала.");
                        written = 0;
                        total = expectedBytes ?? responseBytes;
                        validator = EntityValidator.From(response, uri);
                    }
                    else
                    {
                        throw new InvalidOperationException("Аудиосервер не вернул полный файл или подтверждённое продолжение дорожки.");
                    }

                    file ??= await TempFile.Create(uri, directory, name, Array.Empty<byte>());
                    // Только чтение сети находится внутри NetworkAsync: сбой диска не повторяет HTTP-загрузку.
                    await using (var output = new FileStream(file.FilePath, FileMode.Open, FileAccess.Write,
                        FileShare.None, buffer.Length, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        output.SetLength(written);
                        output.Position = written;
                        // При полном перезапуске старый фрагмент уже освобождён и не искажает оценку места.
                        if (total.HasValue) AudioFiles.EnsureSpace(directory, total.Value - written);
                        await using var source = await NetworkAsync(() => response.Content.ReadAsStreamAsync(ct), ct);
                        using var timed = new AudioIdleTimeoutStream(source, readTimeout ?? client.Timeout);
                        var nextProgress = written + 8 * 1024 * 1024;
                        // Даже при известном размере проверяем конец тела: chunked-ответ может быть длиннее плейлиста.
                        while (true)
                        {
                            var count = await NetworkAsync(() => timed.ReadAsync(buffer.AsMemory(), ct).AsTask(), ct);
                            if (count == 0)
                            {
                                if (total.HasValue && written != total.Value) throw new NetworkReadFailure(false);
                                break;
                            }
                            if (total.HasValue && count > total.Value - written)
                                throw new InvalidOperationException("Аудиосервер прислал больше данных, чем указано в размере дорожки.");
                            await output.WriteAsync(buffer.AsMemory(0, count), ct);
                            written += count;
                            if (written >= nextProgress)
                            {
                                LogProgress(logger, attempt, written, total);
                                nextProgress = written + 8 * 1024 * 1024;
                            }
                        }
                        await output.FlushAsync(ct);
                    }
                    ct.ThrowIfCancellationRequested();
                    AudioFiles.Validate(file);
                    LogProgress(logger, attempt, written, total);
                    ct.ThrowIfCancellationRequested();
                    completed = true;
                    return file;
                }
                catch (NetworkReadFailure failure)
                {
                    ct.ThrowIfCancellationRequested();
                    logger?.LogInformation("Передача аудиотрека прервалась: {Reason}; получено {Bytes} байт, попытка {Attempt}/{Attempts}.",
                        failure.IsTimeout ? "таймаут чтения" : "обрыв соединения", written, attempt, Attempts);
                    if (attempt == Attempts)
                    {
                        var message = $"Аудиосервер прервал передачу дорожки после {Attempts} попыток; получено {written} байт. Неполный аудиотрек удалён. Повторите загрузку позже.";
                        // Сообщение/InnerException транспорта может содержать подписанный URL.
                        if (failure.IsTimeout) throw new TimeoutException(message);
                        throw new IOException(message);
                    }
                    await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
                }
            }
            throw new InvalidOperationException("Не удалось получить аудиотрек.");
        }
        finally
        {
            if (!completed) file?.Dispose();
        }
    }

    private static void LogProgress(ILogger logger, int attempt, long written, long? total)
        => logger?.LogInformation("Аудиотрек: получено {Bytes} из {TotalBytes} байт, попытка {Attempt}/{Attempts}", written, total, attempt, Attempts);

    private static async Task<T> NetworkAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        try { return await action(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new NetworkReadFailure(true); }
        catch (TimeoutException) { ct.ThrowIfCancellationRequested(); throw new NetworkReadFailure(true); }
        catch (IOException) { ct.ThrowIfCancellationRequested(); throw new NetworkReadFailure(false); }
        catch (HttpRequestException error) when (!error.StatusCode.HasValue)
        { ct.ThrowIfCancellationRequested(); throw new NetworkReadFailure(false); }
    }

    private static void ValidateMedia(HttpResponseMessage response)
    {
        var media = response.Content.Headers.ContentType?.MediaType;
        if (media != null && (media.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
            media.Contains("json", StringComparison.OrdinalIgnoreCase) || media.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
            media.Contains("mpegurl", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Вместо аудиотрека сайт вернул страницу, список воспроизведения или ошибку. Архив не будет сохранён.");
        if (response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Аудиосервер вернул сжатое представление дорожки: размер и продолжение файла проверить невозможно.");
    }

    private static void ValidateContinuation(HttpResponseMessage response, bool resume, long written, long? total, EntityValidator validator, Uri requestedUri)
    {
        var range = response.Content.Headers.ContentRange;
        if (!resume || range == null || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) ||
            !range.HasRange || !range.HasLength || range.From != written || range.Length != total || range.To != total - 1 ||
            (response.Content.Headers.ContentLength is { } length && length != total - written) || !validator.Matches(response, requestedUri))
            throw InvalidRange();
    }

    private static InvalidOperationException InvalidRange()
        => new("Аудиосервер вернул неподтверждённое продолжение дорожки. Части разных файлов не будут объединены; повторите загрузку.");

    private sealed class NetworkReadFailure(bool isTimeout) : Exception
    {
        public bool IsTimeout { get; } = isTimeout;
    }

    private sealed record EntityValidator(string Tag, DateTimeOffset? Modified, Uri Resource)
    {
        public static EntityValidator From(HttpResponseMessage response, Uri requestedUri)
        {
            var resource = response.RequestMessage?.RequestUri ?? requestedUri;
            if (response.Headers.ETag is { IsWeak: false } etag && etag.Tag != "*")
                return new(etag.Tag, null, resource);
            // RFC 9110 13.1.5/8.8.2.2: дата допустима только без ETag и при подтверждённой силе.
            // Минутный разрыв консервативно снижает риск разных часов Date/Last-Modified.
            if (!response.Headers.Contains("ETag") && response.Content.Headers.LastModified is { } modified &&
                response.Headers.Date is { } date && date - modified >= TimeSpan.FromMinutes(1))
                return new(null, modified, resource);
            return null;
        }

        public RangeConditionHeaderValue ToIfRange()
            => Tag != null ? new(new EntityTagHeaderValue(Tag)) : new(Modified.Value);

        public bool Matches(HttpResponseMessage response, Uri requestedUri)
            => Uri.Compare(Resource, response.RequestMessage?.RequestUri ?? requestedUri,
                    UriComponents.HttpRequestUrl, UriFormat.UriEscaped, StringComparison.Ordinal) == 0 &&
                (Tag != null ? response.Headers.ETag is { IsWeak: false } etag && etag.Tag == Tag
                    : response.Content.Headers.LastModified == Modified);
    }
}
