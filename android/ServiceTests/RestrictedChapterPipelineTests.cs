using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using E2E.Droid.Services;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.Boovel;
using Elib2Ebook.ExternalServices.Freedom.Getters;

namespace ServiceTests;

/// <summary>Реальные парсеры и сборщики: закрытая глава не превращает всю книгу в успешную загрузку.</summary>
public sealed class RestrictedChapterPipelineTests
{
    private const string CompleteText = "Complete first chapter fixture text.";
    private const string PartialText = "Restricted second chapter teaser.";
    private static Fixture _active;

    [Theory]
    [InlineData("ifreedom.su")]
    [InlineData("boovell.ru")]
    public async Task RestrictedSecondChapterFailsWithoutSavingPartialBook(string host)
    {
        using var fixture = new Fixture(host);

        await fixture.RunAsync(restrictToFirstChapter: false);

        Assert.Equal(new[] { fixture.FirstChapter, fixture.SecondChapter }, fixture.ChapterRequests);
        Assert.Equal(DownloadState.Failed, fixture.Manager.State);
        Assert.NotEqual("Готово", fixture.Manager.Status);
        var error = Assert.Single(fixture.Manager.Errors);
        Assert.Contains("вход", error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Base64", error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fixture.Manager.Saved);
        Assert.Equal(0, fixture.Storage.SaveCalls);
        Assert.Empty(Directory.GetFiles(fixture.OutputDirectory, "*", SearchOption.AllDirectories));
        Assert.DoesNotContain(fixture.Manager.Log, line => line.Contains("Готово:", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Toasts.Toasts, toast => toast.Kind == ToastKind.Success);
        Assert.Contains(fixture.Toasts.Toasts, toast => toast.Kind == ToastKind.Error);

        // Читаем историю заново с диска: нельзя оставить успешную запись без полного файла.
        var record = Assert.Single(new HistoryStore().Records);
        Assert.True(record.Failed);
        Assert.NotNull(record.OperationId);
        Assert.NotNull(record.Failure);
        Assert.Equal(Elib2Ebook.DomainServices.Misc.DownloadStage.Downloading, record.Failure.Stage);
        Assert.Contains(fixture.Manager.StructuredReport, line => line.Contains(record.OperationId) && line.Contains("summary"));
        Assert.Contains("вход", record.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(record.Files);
        Assert.Null(record.Start);
        Assert.Null(record.End);
    }

    [Theory]
    [InlineData("ifreedom.su")]
    [InlineData("boovell.ru")]
    public async Task ExplicitAvailableRangeSavesReadableFb2AndEpub(string host)
    {
        using var fixture = new Fixture(host);

        await fixture.RunAsync(restrictToFirstChapter: true);

        Assert.Equal(new[] { fixture.FirstChapter }, fixture.ChapterRequests);
        Assert.Equal(DownloadState.Done, fixture.Manager.State);
        Assert.Equal("Готово", fixture.Manager.Status);
        Assert.Empty(fixture.Manager.Errors);
        Assert.Equal(1, fixture.Storage.SaveCalls);
        Assert.Contains(fixture.Toasts.Toasts, toast => toast.Kind == ToastKind.Success);
        Assert.DoesNotContain(fixture.Toasts.Toasts, toast => toast.Kind == ToastKind.Error);

        var record = Assert.Single(new HistoryStore().Records);
        Assert.False(record.Failed);
        Assert.Equal(1, record.Start);
        Assert.Equal(1, record.End);
        Assert.Equal(1, record.Chapters);
        Assert.Equal(new[] { "epub", "fb2" }, record.Files.Select(file => file.Extension).Order());
        Assert.Equal(record.Files.Select(file => file.Uri).Order(), fixture.Manager.Saved.Select(file => file.Uri).Order());
        Assert.All(record.Files, file => Assert.True(fixture.Storage.Exists(file)));
        Assert.Equal(2, Directory.GetFiles(fixture.OutputDirectory, "*", SearchOption.AllDirectories).Length);

        var fb2 = XDocument.Load(Assert.Single(record.Files, file => file.Extension == "fb2").Uri);
        XNamespace ns = "http://www.gribuser.ru/xml/fictionbook/2.0";
        var body = Assert.Single(fb2.Root!.Elements(ns + "body"));
        Assert.Single(body.Elements(ns + "section"));
        Assert.Contains(CompleteText, body.Value);
        Assert.DoesNotContain(PartialText, body.Value);

        using var epub = ZipFile.OpenRead(Assert.Single(record.Files, file => file.Extension == "epub").Uri);
        using (var mime = new StreamReader(epub.GetEntry("mimetype")!.Open()))
            Assert.Equal("application/epub+zip", await mime.ReadToEndAsync());
        var pages = epub.Entries.Where(entry => entry.Name.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase)
            || entry.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase)).Select(entry =>
        {
            using var reader = new StreamReader(entry.Open());
            return reader.ReadToEnd();
        }).ToArray();
        Assert.Contains(pages, page => page.Contains(CompleteText, StringComparison.Ordinal));
        Assert.DoesNotContain(pages, page => page.Contains(PartialText, StringComparison.Ordinal)
            || page.Contains("Глава 2", StringComparison.Ordinal) || page.Contains("need_auth", StringComparison.Ordinal));
    }

    internal static void AttachFixtureClient(BookGetterConfig config)
    {
        var fixture = _active ?? throw new InvalidOperationException("Restricted chapter fixture is not active.");
        config.Client.Dispose();
        typeof(BookGetterConfig).GetProperty(nameof(BookGetterConfig.Client))!
            .SetValue(config, new HttpClient(new ResponseHandler(fixture)));
    }

    private sealed class ResponseHandler(Fixture fixture) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(fixture.Host, request.RequestUri!.Host);
            var path = request.RequestUri.AbsolutePath;
            fixture.Requests.Add(path);
            var html = path.TrimEnd('/') == fixture.BookPath.TrimEnd('/') ? fixture.BookPage
                : path == fixture.FirstChapter ? fixture.FirstChapterPage
                : path == fixture.SecondChapter ? fixture.SecondChapterPage
                : throw new InvalidOperationException($"Unexpected fixture request: {request.RequestUri}");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(html, Encoding.UTF8, "text/html")
            });
        }
    }

    private sealed class Fixture : IDisposable
    {
        private const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo GetterTypes = typeof(GetterResolver).GetField("_getterTypes", PrivateStatic)!;
        private static readonly FieldInfo GetterProbes = typeof(GetterResolver).GetField("_probes", PrivateStatic)!;
        private static readonly Type JobType = typeof(DownloadManager).GetNestedType("Job", BindingFlags.NonPublic)!;
        private static readonly MethodInfo RunWorker = typeof(DownloadManager).GetMethod("RunAsync", PrivateInstance)!;
        private readonly object _oldTypes = GetterTypes.GetValue(null);
        private readonly object _oldProbes = GetterProbes.GetValue(null);
        private readonly IPreferences _oldPreferences = Preferences.Default;
        private readonly string _oldCache = FileSystem.CacheDirectory;
        private readonly string _oldData = FileSystem.AppDataDirectory;
        private readonly string _root = Path.Combine(Path.GetTempPath(), "e2e-restricted-chapters-" + Guid.NewGuid().ToString("N"));
        private object _job;

        internal string Host { get; }
        internal string BookPath => Host == "ifreedom.su" ? "/ranobe/test/" : "/story/test/";
        internal string FirstChapter => BookPath + "chapter-1/";
        internal string SecondChapter => BookPath + "chapter-2/";
        internal List<string> Requests { get; } = [];
        internal IEnumerable<string> ChapterRequests => Requests.Where(path => path == FirstChapter || path == SecondChapter);
        internal string OutputDirectory => Path.Combine(_root, "saved");
        internal CopyingStorage Storage { get; }
        internal ToastService Toasts { get; } = new();
        internal DownloadManager Manager { get; }

        internal Fixture(string host)
        {
            Host = host;
            FileSystem.CacheDirectory = Path.Combine(_root, "cache");
            FileSystem.AppDataDirectory = Path.Combine(_root, "data");
            Preferences.Default = new RateLimitFixture.Preferences();
            Directory.CreateDirectory(OutputDirectory);
            GetterTypes.SetValue(null, new[] { typeof(RestrictedFreedomFixtureGetter), typeof(RestrictedBoovellFixtureGetter) });
            GetterProbes.SetValue(null, null);
            _active = this;
            Storage = new CopyingStorage(OutputDirectory);
            Manager = new DownloadManager(new AppSettings(), Storage, new RateLimitFixture.Platform(), new HistoryStore(), Toasts);
        }

        internal Task RunAsync(bool restrictToFirstChapter)
        {
            var request = new DownloadRequest
            {
                Urls = [$"https://{Host}{BookPath}"], Formats = ["fb2", "epub"], NoImage = true,
                Start = restrictToFirstChapter ? 1 : null, End = restrictToFirstChapter ? 1 : null
            };
            _job = Activator.CreateInstance(JobType, request)!;
            typeof(DownloadManager).GetField("_job", PrivateInstance)!.SetValue(Manager, _job);
            typeof(DownloadManager).GetProperty(nameof(DownloadManager.State))!.SetValue(Manager, DownloadState.Running);
            // RunAsync выполняет настоящий DownloadAllAsync и Finish, включая итоговый тост/статус.
            return (Task)RunWorker.Invoke(Manager, [_job])!;
        }

        internal string BookPage => Host == "ifreedom.su"
            ? $"<div class='book-info'><h1>Тестовая книга</h1></div><div class='chapterlinks'>"
                + $"<div class='chapterinfo'><a href='{SecondChapter}'>Глава 2</a></div>"
                + $"<div class='chapterinfo'><a href='{FirstChapter}'>Глава 1</a></div></div>"
            : $"<h1 class='story__identity-title'>Тестовая книга</h1><a class='chapter-group__list-item-link' href='{FirstChapter}'>Глава 1</a>"
                + $"<a class='chapter-group__list-item-link' href='{SecondChapter}'>Глава 2</a>";

        internal string FirstChapterPage => Host == "ifreedom.su"
            ? $"<div class='chapter-content'><p>{CompleteText}</p></div>"
            : EncryptBoovellChapter($"<p>{CompleteText}</p>");

        internal string SecondChapterPage => Host == "ifreedom.su"
            ? $"<div class='chapter-content'><p>{PartialText}</p><a href='/auth/'><div class='nav-subtitle'>"
                + "Для полного прочтения главы, пожалуйста, авторизуйтесь.</div></a></div>"
            : "<html><body data-post-id='116'><section id='chapter-content'><div class='need_auth'>"
                + "БЕСПЛАТНО только для авторизованных пользователей <a href='/login/'>Авторизоваться</a>"
                + "</div></section></body></html>";

        private static string EncryptBoovellChapter(string content)
        {
            const string postId = "115";
            using var aes = Aes.Create();
            aes.Key = SHA256.HashData(Encoding.UTF8.GetBytes(postId + "skajldayzonePVPkruto0"));
            aes.IV = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
            using var encryptor = aes.CreateEncryptor();
            var text = Encoding.UTF8.GetBytes(content);
            var payload = Convert.ToBase64String(aes.IV.Concat(encryptor.TransformFinalBlock(text, 0, text.Length)).ToArray());
            return $"<html><body data-post-id='{postId}'><section id='chapter-content'>{payload}</section></body></html>";
        }

        public void Dispose()
        {
            if (_job != null) ((CancellationTokenSource)JobType.GetProperty("Cts")!.GetValue(_job)!).Dispose();
            _active = null;
            GetterTypes.SetValue(null, _oldTypes);
            GetterProbes.SetValue(null, _oldProbes);
            Preferences.Default = _oldPreferences;
            FileSystem.CacheDirectory = _oldCache;
            FileSystem.AppDataDirectory = _oldData;
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class CopyingStorage(string destination) : IBookStorage
    {
        internal int SaveCalls { get; private set; }
        public string DestinationLabel => "Тестовая папка";
        public Task<IReadOnlyList<SavedFile>> SaveTreeAsync(string sourceDir, Func<SavedFile, SavedFile> decorate,
            CancellationToken cancellationToken = default, IProgress<StorageProgress> progress = null)
        {
            SaveCalls++;
            IReadOnlyList<SavedFile> saved = Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories).Select(source =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(sourceDir, source);
                var path = Path.Combine(destination, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.Copy(source, path);
                return decorate(new SavedFile { Name = Path.GetFileName(path), Folder = Path.GetDirectoryName(relative)!,
                    Uri = path, Size = new FileInfo(path).Length });
            }).ToArray();
            return Task.FromResult(saved);
        }
        public Task<bool> EnsureWriteAccessAsync() => Task.FromResult(true);
        public Task<bool> PickFolderAsync() => Task.FromResult(false);
        public void ResetFolder() { }
        public bool Exists(SavedFile file) => File.Exists(file.Uri);
        public bool Delete(SavedFile file) { File.Delete(file.Uri); return true; }
        public bool Open(SavedFile file) => Exists(file);
        public void Share(IReadOnlyCollection<SavedFile> files) { }
    }
}

// Конструкторы используются GetterResolver для распознавания домена и не создают клиентов.
public sealed class RestrictedFreedomFixtureGetter(BookGetterConfig config) : FreedomGetter(config)
{
    public override Task Init()
    {
        RestrictedChapterPipelineTests.AttachFixtureClient(Config);
        return base.Init();
    }
}

public sealed class RestrictedBoovellFixtureGetter(BookGetterConfig config) : BoovelGetter(config)
{
    public override Task Init()
    {
        RestrictedChapterPipelineTests.AttachFixtureClient(Config);
        return base.Init();
    }
}
