namespace Elib2Ebook.DomainServices.Configs;

/// <summary>Позиции в исходном оглавлении, до скачивания и пропуска недоступных глав.</summary>
public sealed record ChapterSelection(int First, int Last, string FirstTitle, string LastTitle)
{
    public string FileSuffix => First == Last ? $" [глава {First}]" : $" [главы {First}–{Last}]";
}
