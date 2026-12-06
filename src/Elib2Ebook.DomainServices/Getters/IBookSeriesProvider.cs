namespace Elib2Ebook.DomainServices.Getters;

/// <summary>Явная ссылка сайта на цикл/серию, не результат поиска по совпадению названия.</summary>
public sealed record BookSeriesLink(Uri Url, string Title);

/// <summary>Одна книга; положение в списке задаёт порядок чтения, NumberLabel служит только подписью.</summary>
public sealed record SeriesBook(Uri Url, string Title)
{
    public string Author { get; init; }
    public string NumberLabel { get; init; }
    /// <summary>Причина, по которой приложение не умеет скачивать этот тип издания; не проверка покупки.</summary>
    public string UnsupportedReason { get; init; }
}

/// <summary>Полный упорядоченный список книг. Неполный ответ нельзя предлагать как всю серию.</summary>
public sealed record BookSeries(BookSeriesLink Series, IReadOnlyList<SeriesBook> Books, bool IsComplete)
{
    public int? ExpectedCount { get; init; }
    public string[] Warnings { get; init; } = [];
}

/// <summary>Только метаданные: список серий книги и книги выбранной серии, без загрузки глав и файлов.</summary>
public interface IBookSeriesProvider
{
    /// <summary>Поддерживает ли провайдер эту книгу или страницу серии, без сетевого запроса.</summary>
    bool CanGetSeries(Uri url);
    /// <summary>Страница серии требует выбора книг и не должна поступать в обычное скачивание как книга.</summary>
    bool IsSeriesUrl(Uri url);
    Task<IReadOnlyList<BookSeriesLink>> FindSeriesAsync(Uri bookOrSeriesUrl);
    Task<BookSeries> GetSeriesAsync(Uri seriesUrl);
}

public static class BookSeriesLimits
{
    public const int MaximumBooks = 1000;
    public const int MaximumPages = 100;
    public const int MaximumSeries = 100;
}
