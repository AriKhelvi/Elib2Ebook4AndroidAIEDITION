using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Extensions;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.DomainServices.Misc;

/// <summary>Не допускает сохранение HTML/JSON ошибки под видом звукового файла.</summary>
public static class AudioFiles
{
    public static double? ValidDuration(double? value) => value is > 0 && double.IsFinite(value.Value) ? value : null;

    /// <summary>Загрузка с ограниченным восстановлением сетевого обрыва внутри одной дорожки.</summary>
    public static Task<TempFile> DownloadAsync(HttpClient client, Uri uri, string directory, string name,
        CancellationToken ct = default, TimeSpan? readTimeout = null, long? expectedBytes = null, ILogger logger = null)
        => AudioTrackDownload.DownloadAsync(client, uri, directory, name, ct, readTimeout, expectedBytes, logger);

    /// <summary>Предварительная оценка места на локальном томе; ошибки записи всё равно прерывают сборку.</summary>
    public static void EnsureSpace(string directory, long requiredBytes)
    {
        if (requiredBytes <= 0) return;
        long available;
        try { available = new DriveInfo(Path.GetFullPath(directory)).AvailableFreeSpace; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException or ArgumentException)
        {
            // Не каждый провайдер файловой системы сообщает объём. Файлы всё равно пишутся атомарно.
            return;
        }
        const long reserve = 16 * 1024 * 1024;
        if (requiredBytes > available || reserve > available - requiredBytes)
            throw new IOException($"Недостаточно свободного места для аудиокниги: требуется ещё не менее {requiredBytes / 1048576 + reserve / 1048576 + 1} МБ.");
    }

    public static async Task<TempFile> SaveAsync(HttpResponseMessage response, string directory, string name,
        CancellationToken ct = default, TimeSpan? readTimeout = null)
    {
        response.EnsureDownloadSuccess();
        if (response.StatusCode == System.Net.HttpStatusCode.PartialContent || response.Content.Headers.ContentRange != null)
            throw new InvalidOperationException("Сайт вернул только часть аудиотрека. Неполная аудиокнига не будет сохранена.");
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType != null && (mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Contains("json", StringComparison.OrdinalIgnoreCase) || mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Вместо аудиотрека сайт вернул страницу, список воспроизведения или ошибку. Архив не будет сохранён.");

        Directory.CreateDirectory(directory);
        if (response.Content.Headers.ContentLength is { } bytes) EnsureSpace(directory, bytes);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var timed = new AudioIdleTimeoutStream(stream, readTimeout ?? TimeSpan.FromSeconds(120));
        var file = await TempFile.Create(response.RequestMessage?.RequestUri, directory, name, timed, ct);
        try
        {
            Validate(file);
            if (response.Content.Headers.ContentLength is { } expected && new FileInfo(file.FilePath).Length != expected)
                throw new InvalidOperationException("Аудиотрек получен не полностью. Архив не будет сохранён; повторите загрузку.");
            return file;
        }
        catch
        {
            file?.Dispose();
            throw;
        }
    }

    public static void Validate(TempFile file)
    {
        if (file == null || !File.Exists(file.FilePath) || new FileInfo(file.FilePath).Length < 12)
            throw new InvalidOperationException("Аудиотрек отсутствует или пуст. Неполная аудиокнига не будет сохранена.");
        using var stream = file.GetStream();
        Span<byte> header = stackalloc byte[12];
        stream.ReadExactly(header);
        var extension = file.Extension?.ToLowerInvariant();
        var valid = extension switch
        {
            ".mp3" => header[..3].SequenceEqual("ID3"u8) || (header[0] == 0xff && (header[1] & 0xe0) == 0xe0),
            ".m4a" or ".m4b" or ".mp4" => header[4..8].SequenceEqual("ftyp"u8),
            ".aac" => header[0] == 0xff && (header[1] & 0xf6) == 0xf0,
            ".ogg" or ".opus" => header[..4].SequenceEqual("OggS"u8),
            ".flac" => header[..4].SequenceEqual("fLaC"u8),
            ".wav" => header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("WAVE"u8),
            _ => false
        };
        if (!valid)
            throw new InvalidOperationException("Сайт не вернул поддерживаемый аудиофайл. Неполная аудиокнига не будет сохранена.");
    }

    public static void ValidateTracks(Book book)
    {
        if (book.AudioTracks is not { Count: > 0 })
            throw new InvalidOperationException("Не получено ни одного аудиотрека. Проверьте доступ к аудиокниге; пустой архив не будет сохранён.");
        var tracks = book.AudioTracks.OrderBy(track => track.Number).ToArray();
        for (var i = 0; i < tracks.Length; i++)
        {
            if (tracks[i].Number != i + 1)
                throw new InvalidOperationException("Нарушен порядок аудиотреков или часть треков отсутствует. Неполная аудиокнига не будет сохранена.");
            Validate(tracks[i].File);
        }
    }
}
