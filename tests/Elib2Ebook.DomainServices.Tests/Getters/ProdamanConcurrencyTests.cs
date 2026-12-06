using System.Net;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.ExternalServices.Prodaman;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class ProdamanConcurrencyTests
{
    [Fact]
    public async Task ParallelGetterCreationAndReadingPreserveDecodedAndUnmappedCharacters()
    {
        // Распознавание сайтов создаёт геттеры одновременно со скачиванием.
        // Раньше каждый конструктор заново записывал общую Dictionary.
        const int workers = 8;
        using var start = new Barrier(workers);
        var tasks = Enumerable.Range(0, workers).Select(_ => Task.Factory.StartNew(async () =>
        {
            Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(10)));
            for (var attempt = 0; attempt < 32; attempt++)
            {
                using var handler = new AfAuditSupport.Handler(request => TestHttpResponse.Create(HttpStatusCode.OK, request,
                    new StringContent(request.RequestUri!.Query.Contains("page=", StringComparison.Ordinal)
                        ? "<div class='blog-text'><h3>\u25A1\u25A2\u25A3</h3><p>\u02CB\u02CC\u02CD \u2202\u2203\u2204 \u25D0\u25D1\u25D2 — обычный текст ABC 123 😀</p></div>"
                        : "<h1>Проверка</h1>")));
                using var config = AfAuditSupport.Config(handler, new Options { NoImage = true });
                using var getter = new ProdamanGetter(config);
                using var book = await getter.Get(new Uri("https://prodaman.ru/Author/books/Test"));

                var chapter = Assert.Single(book.Chapters);
                Assert.Equal("АБВ", chapter.Title);
                Assert.Contains("ЕКЦ абв нх, — обычный текст ABC 123 😀", chapter.Content);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()).ToArray();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));
    }
}
