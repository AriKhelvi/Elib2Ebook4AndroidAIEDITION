using Elib2Ebook.Domain.Common;

namespace Elib2Ebook.Domain.Book;

public class Book : IDisposable
{
    /// <summary>Самостоятельная аудиокнига не требует текстовых глав или дополнительных файлов.</summary>
    public BookContentKind ContentKind { get; set; }

    public List<AudioTrack> AudioTracks { get; set; } = [];
    public string[] Narrators { get; set; } = [];
    public double? AudioDurationSeconds { get; set; }

    /// <summary>
    /// Название книги
    /// </summary>
    public string Title { get; set; }

    /// <summary>
    /// Автор книги
    /// </summary>
    public Author Author { get; set; }

    /// <summary>
    /// Автор книги
    /// </summary>
    public IEnumerable<Author> CoAuthors { get; set; } = new List<Author>();

    /// <summary>
    /// Описание книги
    /// </summary>
    public string Annotation { get; set; }

    /// <summary>Жанры, явно указанные источником. Метки и фэндомы сюда не подставляются.</summary>
    public IEnumerable<string> Genres { get; set; } = [];

    /// <summary>
    /// Обложка
    /// </summary>
    public TempFile Cover { get; set; }

    /// <summary>
    /// Серия
    /// </summary>
    public Seria Seria { get; set; }

    /// <summary>
    /// Части
    /// </summary>
    public IEnumerable<Chapter> Chapters { get; set; } = new List<Chapter>();

    /// <summary>
    /// Url расположения книги
    /// </summary>
    public Uri Url { get; set; }

    /// <summary>
    /// Дополнительные файлы
    /// </summary>
    public AdditionalFileCollection AdditionalFiles { get; set; } = new();

    /// <summary>
    /// Язык книги
    /// </summary>
    public string Lang { get; set; } = "ru";

    public Book(Uri url)
    {
        Url = url;
    }

    public void Dispose()
    {
        Cover?.Dispose();
        foreach (var track in AudioTracks ?? []) track.File?.Dispose();
        AdditionalFiles?.Dispose();
    }
}
