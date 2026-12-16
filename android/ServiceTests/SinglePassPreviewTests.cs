using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using E2E.Droid.Services;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.LibSocial.Getters;

namespace ServiceTests;

public sealed class SinglePassPreviewTests : IDisposable
{
    private static readonly FieldInfo Types = typeof(GetterResolver).GetField("_getterTypes", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly FieldInfo Probes = typeof(GetterResolver).GetField("_probes", BindingFlags.Static | BindingFlags.NonPublic)!;
    private readonly object _types = Types.GetValue(null);
    private readonly object _probes = Probes.GetValue(null);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "e2e-preview-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _events = [];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SingleCardAndCoverEvenIfPreviewCannotBeDisplayed(bool failUi)
    {
        BookPreview preview = null;
        var result = await Run(HttpStatusCode.OK, value =>
        {
            _events.Add("preview");
            preview = value;
            if (failUi) throw new InvalidOperationException("Окно уже закрыто");
        });

        Assert.Equal(new[] { "card", "cover", "preview", "toc", "chapter" }, _events);
        Assert.Equal("Книга", preview.Title);
        Assert.NotEmpty(preview.Cover);
        Assert.Equal(1, result.Info.Chapters);
        Assert.True(File.Exists(Assert.Single(result.Files)));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task MandatoryCardFailureStopsImmediately(HttpStatusCode status)
    {
        var failure = await Assert.ThrowsAnyAsync<HttpRequestException>(() => Run(status, _ => _events.Add("preview")));
        Assert.Equal(status, failure.StatusCode);
        Assert.Equal(new[] { "card" }, _events);
    }

    [Fact]
    public async Task CancellationFromPreviewDoesNotRequestChapters()
    {
        using var abort = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(HttpStatusCode.OK, _ => abort.Cancel(), abort.Token));
        Assert.Equal(new[] { "card", "cover" }, _events);
    }

    private Task<BookJobResult> Run(HttpStatusCode status, Action<BookPreview> preview, CancellationToken ct = default)
    {
        Types.SetValue(null, new[] { typeof(RanobeLibGetter) });
        Probes.SetValue(null, null);
        var options = new Options
        {
            Url = ["https://ranobelib.me/ru/42--sample"], Format = ["fb2"], Timeout = 10, DelayMode = 1,
            SavePath = Path.Combine(_root, "out"), TempPath = Path.Combine(_root, "tmp")
        };
        return BookPipeline.RunAsync(options, new CallbackLogger(_ => { }), preview, ct,
            mirrorSelectionCaptured: true, configureGetter: (_, config) =>
            {
                config.Client.Dispose();
                var images = typeof(BookGetterConfig).GetField("_optionalImageClient", BindingFlags.Instance | BindingFlags.NonPublic)!;
                (images.GetValue(config) as HttpClient)?.Dispose();
                images.SetValue(config, null);
                typeof(BookGetterConfig).GetProperty(nameof(BookGetterConfig.Client))!
                    .SetValue(config, new HttpClient(new Handler(status, _events)));
            });
    }

    public void Dispose()
    {
        Types.SetValue(null, _types);
        Probes.SetValue(null, _probes);
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class Handler(HttpStatusCode status, List<string> events) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            var response = new HttpResponseMessage { RequestMessage = request };
            switch (path)
            {
                case "/api/manga/42--sample":
                    events.Add("card");
                    response.StatusCode = status;
                    response.Content = JsonContent.Create(new { data = new { id = 42, slug_url = "42--sample",
                        name = "Книга", authors = Array.Empty<object>(), summary = "Описание",
                        cover = new { @default = "https://cover.example.test/book.png" } } });
                    break;
                case "/book.png":
                    events.Add("cover");
                    response.Content = new ByteArrayContent(Convert.FromBase64String(
                        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
                    response.Content.Headers.ContentType = new("image/png");
                    break;
                case "/api/manga/42--sample/chapters":
                    events.Add("toc");
                    response.Content = JsonContent.Create(new { data = new[] { new { volume = "1", number = "1", name = "Глава" } } });
                    break;
                case "/api/manga/42--sample/chapter":
                    events.Add("chapter");
                    response.Content = JsonContent.Create(new { data = new { content = "<p>Содержимое главы.</p>" } });
                    break;
                default: throw new InvalidOperationException(path);
            }
            return Task.FromResult(response);
        }
    }
}
