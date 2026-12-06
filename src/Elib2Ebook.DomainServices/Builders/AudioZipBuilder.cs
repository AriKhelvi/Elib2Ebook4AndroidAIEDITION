using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Misc;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.DomainServices.Builders;

/// <summary>Потоковая сборка аудиокниги; ZipArchive сам включает ZIP64 при превышении границ ZIP.</summary>
public sealed class AudioZipBuilder(Options options, ILogger logger, CancellationToken cancellationToken = default)
    : BuilderBase(options, logger)
{
    public const string Format = "audio-zip";
    protected override string Extension => "zip";

    protected override async Task BuildInternal(Book book, string fileName)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AudioFiles.ValidateTracks(book);
        var tracks = book.AudioTracks.OrderBy(track => track.Number).ToArray();
        var archiveBytes = tracks.Sum(track => new FileInfo(track.File.FilePath).Length)
            + (book.Cover != null && File.Exists(book.Cover.FilePath) ? new FileInfo(book.Cover.FilePath).Length : 0)
            + tracks.Length * 512L + 1024 * 1024;
        AudioFiles.EnsureSpace(Path.GetDirectoryName(Path.GetFullPath(fileName)), archiveBytes);
        var digits = Math.Max(3, tracks.Length.ToString().Length);
        var names = tracks.Select(track => track.Number.ToString("D" + digits) + " - " +
            SafeName(track.Title) + track.File.Extension.ToLowerInvariant()).ToArray();
        var temporary = fileName + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            Logger.LogInformation("Собираю аудиокнигу ZIP: {Tracks} треков. Большой архив может собираться несколько минут.", tracks.Length);
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8);
                for (var i = 0; i < tracks.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Logger.LogInformation("Добавляю аудиотрек в архив {Number}/{Total}", i + 1, tracks.Length);
                    var entry = archive.CreateEntry(names[i], CompressionLevel.NoCompression);
                    await using var source = tracks[i].File.GetStream();
                    await using var target = entry.Open();
                    await source.CopyToAsync(target, 65536, cancellationToken);
                }
                if (book.Cover != null && File.Exists(book.Cover.FilePath))
                {
                    var cover = archive.CreateEntry("cover" + SafeExtension(book.Cover.Extension), CompressionLevel.NoCompression);
                    await using var source = book.Cover.GetStream();
                    await using var target = cover.Open();
                    await source.CopyToAsync(target, 65536, cancellationToken);
                }
                var info = archive.CreateEntry("metadata.json", CompressionLevel.Optimal);
                await using var metadata = info.Open();
                // Не сохраняем адреса аудиофайлов: подписанные URL могут содержать сеанс.
                await JsonSerializer.SerializeAsync(metadata, new
                {
                    title = book.Title, author = book.Author?.Name,
                    coAuthors = (book.CoAuthors ?? []).Select(author => author.Name).ToArray(),
                    annotation = book.Annotation, language = book.Lang,
                    narrators = book.Narrators ?? [], durationSeconds = AudioFiles.ValidDuration(book.AudioDurationSeconds),
                    series = book.Seria?.Name, seriesNumber = book.Seria?.Number,
                    tracks = tracks.Select((track, index) => new { number = track.Number, title = track.Title, file = names[index],
                        durationSeconds = AudioFiles.ValidDuration(track.DurationSeconds) })
                }, new JsonSerializerOptions { WriteIndented = true }, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, fileName, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static string SafeName(string value)
    {
        var safe = new string((value ?? "Аудиотрек").Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        if (safe.Length > 100) safe = string.Concat(safe.EnumerateRunes().Take(100).Select(r => r.ToString()));
        return string.IsNullOrWhiteSpace(safe) ? "Аудиотрек" : safe;
    }

    private static string SafeExtension(string extension)
        => extension?.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" ? extension.ToLowerInvariant() : ".img";
}
