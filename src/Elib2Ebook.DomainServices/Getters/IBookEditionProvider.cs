using Elib2Ebook.Domain.Book;

namespace Elib2Ebook.DomainServices.Getters;

/// <summary>Явно связанное сайтом издание. Наличие карточки не подтверждает право скачать полный файл.</summary>
public sealed record BookEdition(Uri Url, BookContentKind Kind, string Title)
{
    public string Author { get; init; }
    public string[] Narrators { get; init; } = [];
    public double? DurationSeconds { get; init; }
    public bool IsOriginal { get; init; }
    public bool IsPreferred { get; init; }
}

/// <summary>Только публичные метаданные связанных текстовых и аудиоизданий, без скачивания содержимого.</summary>
public interface IBookEditionProvider
{
    Task<IReadOnlyList<BookEdition>> GetEditionsAsync(Uri url);
}
