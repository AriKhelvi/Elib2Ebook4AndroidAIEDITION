// ============================================================================
// E2E для Android — состояние формы на главном экране между переходами по вкладкам
// ----------------------------------------------------------------------------
// [AI-EDITION] Сгенерировано ИИ (Claude, Anthropic) под присмотром человека. Стабильность не гарантируется — см. android/README.md.
// ============================================================================

namespace E2E.Droid.Services;

/// <summary>Состояние формы на главной: переживает переходы между вкладками.</summary>
public sealed class FormState
{
    public string Urls { get; set; } = string.Empty;
    public bool SeparateEditions { get; set; }
    public bool SeriesSelectionActive { get; private set; }
    public string SelectedSeriesTitle { get; private set; }
    public bool ShowRange { get; set; }
    public bool RangeByName { get; set; }
    public string StartNum { get; set; } = string.Empty;
    public string EndNum { get; set; } = string.Empty;
    public string StartName { get; set; } = string.Empty;
    public string EndName { get; set; } = string.Empty;

    public void ResetSeriesSelection()
    {
        SeriesSelectionActive = false;
        SelectedSeriesTitle = null;
    }

    public void ApplySeriesSelection(BookSeriesSelection selection)
    {
        var urls = selection.Books.Where(book => string.IsNullOrWhiteSpace(book.UnsupportedReason))
            .Select(book => book.Url.AbsoluteUri).Distinct(StringComparer.Ordinal).ToArray();
        if (urls.Length == 0) throw new InvalidOperationException("Выберите хотя бы одну поддерживаемую книгу серии.");
        Urls = string.Join('\n', urls);
        SeriesSelectionActive = true;
        SelectedSeriesTitle = selection.Series.Title;
        SeparateEditions = true;
        StartNum = EndNum = StartName = EndName = string.Empty;
        RangeByName = ShowRange = false;
    }

    // Порядок скачивания остаётся порядком серии. Контекст выбора текстового формата — отдельный.
    public string FormatContextUrl()
    {
        var urls = Formatting.ParseUrls(Urls);
        return SeriesSelectionActive
            ? urls.FirstOrDefault(url => !FormatSupport.IsAudio(url) && !FormatSupport.IsComic(url)) ?? urls.FirstOrDefault()
            : urls.FirstOrDefault();
    }

    public IReadOnlyDictionary<string, string> SeriesFormats(string textFormat)
        => Formatting.ParseUrls(Urls).ToDictionary(url => url, url => FormatSupport.ForUrl(url, textFormat), StringComparer.Ordinal);

}
