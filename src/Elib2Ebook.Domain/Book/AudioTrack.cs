using Elib2Ebook.Domain.Common;

namespace Elib2Ebook.Domain.Book;

/// <summary>Одна обязательная часть аудиокниги; порядок задаёт оглавление сайта.</summary>
public sealed record AudioTrack(int Number, string Title, TempFile File)
{
    public double? DurationSeconds { get; init; }
}

public enum BookContentKind
{
    Text,
    Audio
}
