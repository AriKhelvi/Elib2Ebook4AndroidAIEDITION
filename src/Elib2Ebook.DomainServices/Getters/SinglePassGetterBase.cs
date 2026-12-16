using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;

namespace Elib2Ebook.DomainServices.Getters;

/// <summary>Карточка и обложка уже получены для книги. Передаём их до загрузки глав без второго запроса.</summary>
public abstract class SinglePassGetterBase(BookGetterConfig config) : GetterBase(config)
{
    /// <summary>Вызывается синхронно. Владельцем книги и её временных файлов остаётся загрузчик.</summary>
    public Action<Book> OnPreview { private get; set; }

    protected async Task<Book> CompleteBookAsync(Book book, Func<Task<IEnumerable<Chapter>>> loadChapters)
    {
        try
        {
            Config.CancellationToken.ThrowIfCancellationRequested();
            OnPreview?.Invoke(book);
            Config.CancellationToken.ThrowIfCancellationRequested();
            book.Chapters = await loadChapters();
            return book;
        }
        catch
        {
            book.Dispose();
            throw;
        }
    }
}
