using System.IO.Compression;
using System.Net;
using System.Reflection;
using E2E.Droid.Services;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;

namespace ServiceTests;

public sealed class ComicPageCompletenessTests
{
    [Theory]
    [InlineData("<img>")]
    [InlineData("<img src=''>")]
    [InlineData("<img src='http://[invalid'>")]
    public async Task MissingPageAddressFailsBeforeAnyArchiveIsCreated(string broken)
    {
        using var fixture = new Fixture("<img src='/first.png'>" + broken);

        await Assert.ThrowsAnyAsync<Exception>(fixture.Run);

        Assert.Empty(Directory.GetFiles(fixture.OutputDirectory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task TextPlaceholderInsteadOfComicPagesCannotBecomeSuccessfulEmptyArchive()
    {
        using var fixture = new Fixture("<p>Страницы комикса не загрузились</p>");

        await Assert.ThrowsAsync<InvalidOperationException>(fixture.Run);

        Assert.Empty(Directory.GetFiles(fixture.OutputDirectory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task EmptySrcWithDataSrcSavesBothPagesInSourceOrder()
    {
        using var fixture = new Fixture("<img src='/first.png'><img src='' data-src='/second.png'>");

        var result = await fixture.Run();

        using var archive = ZipFile.OpenRead(Assert.Single(result.Files));
        Assert.Equal(2, archive.Entries.Count);
        for (var index = 0; index < 2; index++)
        {
            using var source = archive.Entries[index].Open();
            using var bytes = new MemoryStream();
            await source.CopyToAsync(bytes);
            Assert.Equal(index + 1, bytes.ToArray()[^1]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TextInsteadOfComicPagesFailsWithoutSavingAnEmptyOrPartialArchive(bool withValidChapter)
    {
        const string missing = "<p>Текстовая заглушка вместо страниц комикса</p>";
        using var fixture = new Fixture(withValidChapter ? ["<img src='/first.png'>", missing] : [missing]);

        await Assert.ThrowsAsync<InvalidOperationException>(fixture.Run);

        Assert.Empty(Directory.GetFiles(fixture.OutputDirectory, "*", SearchOption.AllDirectories));
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly FieldInfo Types = typeof(GetterResolver).GetField("_getterTypes", BindingFlags.Static | BindingFlags.NonPublic)!;
        private static readonly FieldInfo Probes = typeof(GetterResolver).GetField("_probes", BindingFlags.Static | BindingFlags.NonPublic)!;
        private readonly object _previousTypes = Types.GetValue(null);
        private readonly object _previousProbes = Probes.GetValue(null);
        private readonly string _root = Path.Combine(Path.GetTempPath(), "e2e-comic-address-" + Guid.NewGuid().ToString("N"));
        private readonly string[] _html;
        internal string OutputDirectory => Path.Combine(_root, "out");

        internal Fixture(params string[] html)
        {
            _html = html;
            Types.SetValue(null, new[] { typeof(ComicAddressFixtureGetter) });
            Probes.SetValue(null, null);
        }

        internal Task<BookJobResult> Run()
        {
            var options = new Options { Url = ["https://mangalib.me/ru/manga/synthetic"], Format = ["cbz"],
                Timeout = 30, DelayMode = 1, SavePath = OutputDirectory, TempPath = Path.Combine(_root, "tmp") };
            return BookPipeline.RunAsync(options, new CallbackLogger(_ => { }), null, CancellationToken.None,
                mirrorSelectionCaptured: true, configureGetter: (getter, config) =>
                {
                    ((ComicAddressFixtureGetter)getter).Html = _html;
                    config.Client.Dispose();
                    typeof(BookGetterConfig).GetProperty(nameof(BookGetterConfig.Client))!.SetValue(config, new HttpClient(new PngHandler()));
                });
        }

        public void Dispose()
        {
            Types.SetValue(null, _previousTypes);
            Probes.SetValue(null, _previousProbes);
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    public sealed class ComicAddressFixtureGetter(BookGetterConfig config) : GetterBase(config)
    {
        internal string[] Html { get; set; } = [];
        protected override Uri SystemUrl => new("https://mangalib.me/");
        public override async Task<Book> Get(Uri url)
        {
            var chapters = new List<Chapter>();
            foreach (var html in Html)
            {
                var document = html.AsHtmlDoc();
                var images = (await GetImages(document, SystemUrl)).ToArray();
                chapters.Add(new Chapter { Title = "Глава", Content = document.DocumentNode.InnerHtml, Images = images });
            }
            return new Book(url) { Title = "Синтетический комикс", Author = new Author("Тест"),
                Chapters = chapters };
        }
    }

    private sealed class PngHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("https", request.RequestUri!.Scheme);
            Assert.Equal("mangalib.me", request.RequestUri.Host);
            Assert.True(request.RequestUri.AbsolutePath is "/first.png" or "/second.png");
            var content = new ByteArrayContent([137, 80, 78, 71, 13, 10, 26, 10,
                request.RequestUri.AbsolutePath == "/first.png" ? (byte)1 : (byte)2]);
            content.Headers.ContentType = new("image/png");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = content });
        }
    }
}
