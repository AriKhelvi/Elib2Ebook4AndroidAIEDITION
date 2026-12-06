using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Http;
using Elib2Ebook.ExternalServices.LibSocial.Getters;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class SlashLibRoutingTests
{
    private const string Slug = "178282--shino-to-ren";

    [Theory]
    [InlineData("https://v2.slashlib.me/ru/manga/178282--shino-to-ren?ui=8188222", false)]
    [InlineData("https://v2.slashlib.me/ru/178282--shino-to-ren", false)]
    [InlineData("https://v2.shlib.life/ru/manga/178282--shino-to-ren?ui=8188222", true)]
    [InlineData("https://v2.shlib.life/ru/178282--shino-to-ren?bid=77", true)]
    public async Task SelectedSlashLibSessionUsesDedicatedApiAndCdnForPreviewAndBook(string address, bool mirror)
    {
        var source = new Uri(address);
        var route = new SiteMirrorRoute(new Uri("https://v2.slashlib.me"), new Uri("https://v2.slashlib.me"),
            new Uri("https://v2.shlib.life"), true);
        var url = mirror ? route.Canonicalize(source) : source;
        var options = new Options { Url = [url.AbsoluteUri], Start = 1, End = 1, NoChapters = true,
            SiteSession = new("libsocial", "private-slash-token", "v2.slashlib.me") };
        var paths = new List<string>();
        var pixels = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/l1sAAAAASUVORK5CYII=");
        var transport = new AfAuditSupport.Handler(request =>
        {
            paths.Add(request.RequestUri.IdnHost + request.RequestUri.AbsolutePath);
            if (request.RequestUri.IdnHost is "img3.hentaicdn.org" or "cover.hentaicdn.org")
            {
                Assert.Null(request.Headers.Authorization);
                var content = new ByteArrayContent(pixels);
                content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                return new(HttpStatusCode.OK) { Content = content };
            }
            Assert.Equal("hapi.hentaicdn.org", request.RequestUri.IdnHost);
            Assert.Equal("2", request.Headers.GetValues("Site-Id").Single());
            Assert.Equal("private-slash-token", request.Headers.Authorization?.Parameter);
            return request.RequestUri.AbsolutePath switch
            {
                "/api/auth/me" => new(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":{\"id\":42}}", Encoding.UTF8, "application/json")
                },
                "/api/manga/" + Slug => AfAuditSupport.Json(new
                {
                    data = new { id = 178282, slug_url = Slug, name = "Сино и Рэн", is_licensed = false,
                        authors = Array.Empty<object>(), cover = new { @default = "https://cover.hentaicdn.org/cover.png" }, summary = "Описание" }
                }),
                "/api/manga/" + Slug + "/chapters" => AfAuditSupport.Json(new
                {
                    data = new[] { new { volume = "1", number = "1", name = "Глава", branches = new[] { new { branch_id = 77 } } } }
                }),
                "/api/manga/" + Slug + "/chapter" => AfAuditSupport.Json(new
                {
                    data = new { pages = new[] { new { url = "/manga/shino-to-ren/chapters/1/page.png" } } }
                }),
                _ => throw new InvalidOperationException("Неожиданный маршрут SlashLib")
            };
        });
        HttpMessageHandler pipeline = new CredentialHeaderScopeHandler(options) { InnerHandler = transport };
        if (mirror) pipeline = new MirrorRoutingHandler(route) { InnerHandler = pipeline };
        using var config = AfAuditSupport.Config(pipeline, options);
        using var getter = new SlashLibGetter(config);
        await getter.Init();
        await getter.Authorize();
        using (var preview = await getter.Get(url)) Assert.Empty(preview.Chapters);
        options.NoChapters = false;
        using var book = await getter.Get(url);

        Assert.Equal("Сино и Рэн", book.Title);
        var chapter = Assert.Single(book.Chapters);
        Assert.Equal(pixels, Assert.Single(chapter.Images).Content);
        Assert.Equal(2, paths.Count(path => path == "hapi.hentaicdn.org/api/manga/" + Slug));
        Assert.Contains("hapi.hentaicdn.org/api/manga/" + Slug + "/chapters", paths);
        Assert.Contains("img3.hentaicdn.org/manga/shino-to-ren/chapters/1/page.png", paths);
        Assert.DoesNotContain(paths, path => path.StartsWith("api.cdnlibs.org/") || path.StartsWith("img3.cdnlibs.org/"));
    }

    [Theory]
    [InlineData("mangalib.me")]
    [InlineData("mangalib.org")]
    [InlineData("ranobelib.me")]
    [InlineData("hentailib.me")]
    [InlineData("v2.shlib.life")]
    public async Task OtherSiteSessionNeverReachesSlashLibApi(string savedHost)
    {
        var transport = new AfAuditSupport.Handler(_ => throw new InvalidOperationException("Токен чужого сайта не должен отправляться"));
        using var config = AfAuditSupport.Config(transport, new Options { SiteSession = new("libsocial", "private-token", savedHost) });
        using var getter = new SlashLibGetter(config);
        await getter.Init();

        await Assert.ThrowsAsync<InvalidOperationException>(getter.Authorize);

        Assert.Equal(0, transport.Calls);
    }
}
