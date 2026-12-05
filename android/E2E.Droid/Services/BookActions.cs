// ============================================================================
// E2E для Android — действия с записью о книге: скачать заново, поделиться, обложка для экрана
// ----------------------------------------------------------------------------
// [AI-EDITION] Сгенерировано ИИ (Claude, Anthropic) под присмотром человека. Стабильность не гарантируется — см. android/README.md.
// ============================================================================

namespace E2E.Droid.Services;

/// <summary>Общие действия вкладки «Книги» и экрана книги.</summary>
public sealed class BookActions(
    DownloadManager downloads,
    FormState form,
    AppSettings settings,
    IBookStorage storage,
    ToastService toasts)
{
    /// <summary>
    /// Скачать книгу ещё раз с теми же форматом и настройками (и сохранённым логином для сайта, если он есть).
    /// </summary>
    /// <returns>true — загрузка началась (пора показать главный экран).</returns>
    public async Task<bool> RetryAsync(BookRecord record)
    {
        if (downloads.IsRunning)
        {
            toasts.Show("Сейчас идёт другое скачивание — повторите, когда оно закончится");
            return false;
        }

        var started = await downloads.StartAsync(DownloadRequest.FromHistory(record, settings.TextFormat));

        // Главный экран покажет, что качаем. Только если запустили именно мы: при двойном нажатии
        // второй вызов не должен подменять ссылку в поле
        if (started)
        {
            form.Urls = record.Url;
            form.SeparateEditions = record.SeparateEditions;
        }

        return started;
    }

    /// <summary>«Поделиться» всеми файлами книги, которые ещё на месте.</summary>
    public void Share(BookRecord record)
    {
        var files = record.Files.Where(storage.Exists).ToList();
        if (files.Count == 0)
        {
            toasts.Show("Файлов этой книги больше нет — скачайте её заново", ToastKind.Error);
            return;
        }

        storage.Share(files);
    }

    /// <summary>
    /// Адрес миниатюры обложки для &lt;img src&gt; (/_covers/…): файл из личной папки приложения встроенному
    /// браузеру отдаёт AppBlazorWebView — без чтения файла в base64. null — миниатюры нет.
    /// </summary>
    public static string CoverUrl(BookRecord record)
    {
        try
        {
            return CoverThumbnails.UrlFor(record.CoverPath);
        }
        catch
        {
            return null;
        }
    }
}
