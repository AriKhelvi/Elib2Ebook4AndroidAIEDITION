namespace Elib2Ebook.ExternalServices.Jaomix;

/// <summary>Одно ручное подтверждение для остановленной главы. Секреты сеанса сюда не входят.</summary>
public sealed record JaomixCaptchaChallenge(Guid Id, Uri ChapterUri, string ChapterTitle, int Attempt)
{
    public string UserAgent { get; init; }
    public override string ToString() => $"JaomixCaptchaChallenge {{ Id = {Id}, Attempt = {Attempt} }}";
}

/// <summary>Явная отмена пользователем, в отличие от сетевого TaskCanceledException.</summary>
public sealed class JaomixCaptchaCancelledException(CancellationToken cancellationToken = default)
    : OperationCanceledException("Ручная проверка Jaomix отменена.", cancellationToken);
