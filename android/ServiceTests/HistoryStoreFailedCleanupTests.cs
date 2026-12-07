using E2E.Droid.Services;

namespace ServiceTests;

public sealed class HistoryStoreFailedCleanupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "e2e-history-cleanup-" + Guid.NewGuid().ToString("N"));
    private readonly string _previousData = FileSystem.AppDataDirectory;

    public HistoryStoreFailedCleanupTests()
    {
        Directory.CreateDirectory(_root);
        FileSystem.AppDataDirectory = _root;
    }

    [Fact]
    public void RemovesOnlyFailedAttemptsPreservesOrderAndAllFilesAcrossReload()
    {
        var history = new HistoryStore();
        var successful = Record("success", null, withFile: true);
        var failed = Record("failed", "Сайт отклонил запрос", withFile: true);
        // Ошибка прежней попытки не должна удалить успешную запись той же самой книги.
        failed.Url = successful.Url;
        var noError = Record("without-error", "", withFile: false);
        var secondFailure = Record("other-failure", "Истёк таймаут", withFile: false);
        foreach (var record in new[] { successful, failed, noError, secondFailure }) history.Add(record);
        var files = new[] { successful, failed, noError, secondFailure }
            .SelectMany(record => record.Files.Select(file => file.Uri).Append(record.CoverPath))
            .ToDictionary(path => path, File.ReadAllText);
        var changes = 0;
        history.Changed += () => changes++;

        var removed = history.RemoveFailed();

        Assert.Equal(2, removed);
        Assert.Equal(1, changes);
        Assert.Equal(new[] { noError.Id, successful.Id }, history.Records.Select(record => record.Id));
        Assert.Equal(new[] { noError.Id, successful.Id }, new HistoryStore().Records.Select(record => record.Id));
        Assert.Null(history.Get(failed.Id));
        Assert.Same(successful, history.Get(successful.Id));
        foreach (var file in files) Assert.Equal(file.Value, File.ReadAllText(file.Key));
    }

    [Fact]
    public void NoFailedRecordsDoesNotRewriteHistoryOrNotifySubscribers()
    {
        var history = new HistoryStore();
        history.Add(Record("success", null, withFile: true));
        var before = File.ReadAllBytes(Path.Combine(_root, "books.json"));
        var changes = 0;
        history.Changed += () => changes++;

        Assert.Equal(0, history.RemoveFailed());

        Assert.Equal(0, changes);
        Assert.Single(history.Records);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_root, "books.json")));
    }

    [Fact]
    public void RemovingAllFailuresKeepsDownloadsAndAcceptsLaterSuccessfulCompletion()
    {
        var history = new HistoryStore();
        var failed = Record("failed", "Ошибка скачивания", withFile: true);
        history.Add(failed);

        Assert.Equal(1, history.RemoveFailed());
        Assert.Empty(new HistoryStore().Records);
        Assert.True(File.Exists(failed.Files.Single().Uri));
        Assert.True(File.Exists(failed.CoverPath));

        // Завершение работающего задания добавляет обычную запись независимо от очистки прежних ошибок.
        var completed = Record("later-success", null, withFile: true);
        history.Add(completed);
        Assert.Equal(completed.Id, Assert.Single(new HistoryStore().Records).Id);
    }

    [Theory]
    [InlineData("add")]
    [InlineData("remove")]
    [InlineData("remove-file")]
    [InlineData("clear")]
    [InlineData("remove-failed")]
    public void FailedWritePreservesPublishedRecordsFilesAndCoversUntilSuccessfulRetry(string operation)
    {
        var history = new HistoryStore();
        var successful = Record("success", null, withFile: true);
        var failed = Record("failed", "Ошибка скачивания", withFile: true);
        var added = Record("new", null, withFile: true);
        history.Add(successful);
        history.Add(failed);
        var before = File.ReadAllBytes(Path.Combine(_root, "books.json"));
        var changes = 0;
        history.Changed += () => changes++;

        // Запись временного файла гарантированно невозможна, как при заполненном/недоступном диске.
        var blockedPath = Path.Combine(_root, "books.json.tmp");
        Directory.CreateDirectory(blockedPath);
        var error = Xunit.Record.Exception(Apply);

        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        Assert.Equal(0, changes);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_root, "books.json")));
        Assert.Equal(new[] { failed.Id, successful.Id }, history.Records.Select(record => record.Id));
        Assert.Equal(new[] { failed.Id, successful.Id }, new HistoryStore().Records.Select(record => record.Id));
        Assert.Same(successful, history.Get(successful.Id));
        Assert.Single(successful.Files);
        Assert.True(File.Exists(successful.CoverPath));
        Assert.True(File.Exists(failed.CoverPath));

        Directory.Delete(blockedPath);
        Apply();

        Assert.Equal(1, changes);
        Assert.Equal(history.Records.Select(record => record.Id), new HistoryStore().Records.Select(record => record.Id));
        Assert.Equal(operation is "add" or "remove-failed", File.Exists(successful.CoverPath));
        Assert.Equal(operation != "clear", File.Exists(failed.CoverPath));
        Assert.True(File.Exists(successful.Files.Single().Uri));
        Assert.True(File.Exists(failed.Files.Single().Uri));

        void Apply()
        {
            switch (operation)
            {
                case "add": history.Add(added); break;
                case "remove": history.Remove(successful.Id); break;
                case "remove-file": history.RemoveFile(successful.Id, successful.Files.Single().Id); break;
                case "clear": history.Clear(); break;
                case "remove-failed": history.RemoveFailed(); break;
                default: throw new ArgumentOutOfRangeException(nameof(operation));
            }
        }
    }

    [Fact]
    public void EvictedCoverIsDeletedOnlyAfterNewHistoryWasSaved()
    {
        var oldest = Record("oldest", null, withFile: true);
        var records = Enumerable.Range(0, 299).Select(index => new BookRecord { Id = "existing-" + index }).Append(oldest).ToList();
        File.WriteAllText(Path.Combine(_root, "books.json"), System.Text.Json.JsonSerializer.Serialize(records));
        var history = new HistoryStore();
        var added = Record("new", null, withFile: true);
        var blockedPath = Path.Combine(_root, "books.json.tmp");
        Directory.CreateDirectory(blockedPath);

        var error = Xunit.Record.Exception(() => history.Add(added));

        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        Assert.Equal(300, history.Records.Count);
        Assert.Equal(oldest.Id, history.Records.Last().Id);
        Assert.True(File.Exists(oldest.CoverPath));

        Directory.Delete(blockedPath);
        history.Add(added);

        Assert.Equal(300, history.Records.Count);
        Assert.Equal(added.Id, history.Records.First().Id);
        Assert.Null(history.Get(oldest.Id));
        Assert.DoesNotContain(new HistoryStore().Records, record => record.Id == oldest.Id);
        Assert.False(File.Exists(oldest.CoverPath));
        Assert.True(File.Exists(oldest.Files.Single().Uri));
    }

    private BookRecord Record(string id, string error, bool withFile)
    {
        var cover = Path.Combine(_root, id + ".jpg");
        File.WriteAllText(cover, "Обложка " + id);
        var record = new BookRecord { Id = id, Url = "https://books.example/" + id, Title = id, Error = error, CoverPath = cover };
        if (withFile)
        {
            var path = Path.Combine(_root, id + ".fb2");
            File.WriteAllText(path, "Книга " + id);
            record.Files.Add(new SavedFile { Name = id + ".fb2", Uri = path });
        }
        return record;
    }

    public void Dispose()
    {
        FileSystem.AppDataDirectory = _previousData;
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
