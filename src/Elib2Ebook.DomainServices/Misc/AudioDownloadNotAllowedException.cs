namespace Elib2Ebook.DomainServices.Misc;

public sealed class AudioDownloadNotAllowedException() : InvalidOperationException(
    "Ссылка ведёт на аудиокнигу. Проверка текстовых глав пропущена, аудиокнига целиком не скачивалась.");
