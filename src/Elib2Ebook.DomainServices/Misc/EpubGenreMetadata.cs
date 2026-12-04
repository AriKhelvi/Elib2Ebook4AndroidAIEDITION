using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace Elib2Ebook.DomainServices.Misc;

/// <summary>Текущий EpubSharp не предоставляет AddSubject. Меняем OPF, остальные файлы копируем потоком.</summary>
internal static class EpubGenreMetadata
{
    public static async Task WriteAsync(string fileName, IEnumerable<string> sourceGenres)
    {
        var genres = BookGenres.Normalize(sourceGenres);
        if (genres.Length == 0) return;
        var temporary = fileName + ".genres-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var source = ZipFile.OpenRead(fileName))
            {
                var opf = source.Entries.SingleOrDefault(entry => entry.FullName.EndsWith(".opf", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("В EPUB не найден единственный файл метаданных.");
                // Только маленький OPF попадает в память; главы и изображения не распаковываются целиком.
                if (opf.Length > 2 * 1024 * 1024) throw new InvalidDataException("Метаданные EPUB слишком велики.");
                XDocument document;
                using (var input = opf.Open())
                using (var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
                    document = XDocument.Load(reader);
                XNamespace dc = "http://purl.org/dc/elements/1.1/";
                var metadata = document.Root?.Element(document.Root.Name.Namespace + "metadata")
                    ?? throw new InvalidDataException("В EPUB отсутствует раздел метаданных.");
                var existing = metadata.Elements(dc + "subject").Select(element => element.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var genre in genres) if (existing.Add(genre)) metadata.Add(new XElement(dc + "subject", genre));

                await using var outputFile = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
                using var output = new ZipArchive(outputFile, ZipArchiveMode.Create, leaveOpen: true);
                foreach (var entry in source.Entries.OrderBy(entry => entry.FullName == "mimetype" ? 0 : 1))
                {
                    var next = output.CreateEntry(entry.FullName, entry.FullName == "mimetype" ? CompressionLevel.NoCompression : CompressionLevel.Optimal);
                    next.LastWriteTime = entry.LastWriteTime;
                    await using var target = next.Open();
                    if (ReferenceEquals(entry, opf))
                    {
                        await using var writer = XmlWriter.Create(target, new XmlWriterSettings { Async = true, Encoding = new System.Text.UTF8Encoding(false) });
                        await document.SaveAsync(writer, CancellationToken.None);
                    }
                    else
                    {
                        await using var input = entry.Open();
                        await input.CopyToAsync(target);
                    }
                }
            }
            File.Move(temporary, fileName, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
