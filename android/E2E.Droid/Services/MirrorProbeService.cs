using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Misc;
using Microsoft.Extensions.Logging.Abstractions;

namespace E2E.Droid.Services;

public sealed record MirrorProbeResult(bool Success, string Message);

/// <summary>Проверяет публичную карточку тем же загрузчиком без аккаунта и без сохранения книги.</summary>
public sealed class MirrorProbeService(OwnerDiagnosticsService ownerDiagnostics = null)
{
    public async Task<MirrorProbeResult> CheckAsync(string canonicalUrl, string mirrorUrl, string bookUrl, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var canonical = SiteMirrorRoute.Origin(GetterResolver.CanonicalSite(new Uri(canonicalUrl)));
        var mirror = MirrorStore.ParseMirrorOrigin(mirrorUrl);
        if (!Uri.TryCreate(bookUrl?.Trim(), UriKind.Absolute, out var book) ||
            !string.IsNullOrEmpty(book.UserInfo) || !SiteMirrorRoute.SameOrigin(book, mirror) && !SiteMirrorRoute.SameOrigin(book, canonical))
            throw new ArgumentException("Для проверки нужна ссылка на публичную книгу выбранного сайта или зеркала.");
        var route = new SiteMirrorRoute(book, canonical, mirror, false);
        book = route.Canonicalize(book);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(35));
        var options = new Options { Url = [book.AbsoluteUri], NoChapters = true, NoImage = true, Additional = false, Timeout = 20, DelayMode = 2 };
        var fullTrace = ownerDiagnostics?.Capture;
        var logger = fullTrace == null ? (Microsoft.Extensions.Logging.ILogger)NullLogger.Instance
            : new CallbackLogger(_ => { }, fullTrace: fullTrace);
        fullTrace?.Write("mirror-probe", $"site={canonical}; mirror={mirror}; book={book}");
        using var config = BookGetterConfig.GetDefault(options, logger, route, fullTrace);
        config.CancellationToken = deadline.Token;
        config.ValidateSelectedChapterCount = count =>
        {
            if (count > 0) throw new InvalidOperationException("Этот загрузчик не поддерживает отдельную проверку карточки. Полное скачивание для проверки зеркала не запускается.");
        };
        config.Client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
        using var stop = deadline.Token.Register(config.Client.CancelPendingRequests);
        try
        {
            using var getter = GetterResolver.Create(config, book);
            await getter.Init();
            deadline.Token.ThrowIfCancellationRequested();
            using var preview = await getter.GetPreview(book);
            deadline.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(preview?.Title))
                return new(false, "Зеркало ответило, но загрузчик не распознал название книги. Совместимость не подтверждена.");
            if (config.MirrorMetadataResponses == 0)
                return new(false, "Загрузчик получил карточку через отдельный API, но не получил HTML/JSON с выбранного зеркала. Совместимость самого зеркала не подтверждена.");
            return new(true, $"Карточка «{preview.Title}» распознана без входа. Это проверка разметки, а не доверия владельцу домена или доступа к платным главам.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return new(false, "Проверка не завершилась за 35 секунд. Совместимость не подтверждена."); }
        catch (Exception error)
        {
            fullTrace?.Write("mirror-probe-error", error.ToString());
            return new(false, "Проверка не удалась: " + LogText.Clean(error.Message));
        }
        finally
        {
            fullTrace?.Write("mirror-probe-end", "Проверка завершена.");
            if (ownerDiagnostics != null)
                await ownerDiagnostics.AutoSaveAsync(fullTrace, ["Завершена проверка зеркала. Подробности — в приватном ZIP."]);
        }
    }
}
