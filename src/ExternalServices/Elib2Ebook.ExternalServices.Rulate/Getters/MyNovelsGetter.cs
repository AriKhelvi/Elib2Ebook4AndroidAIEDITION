using Elib2Ebook.DomainServices.Configs;

namespace Elib2Ebook.ExternalServices.Rulate.Getters;

public class MyNovelsGetter(BookGetterConfig config) : RulateGetterBase(config)
{
    protected override Uri SystemUrl => new("https://mynovels.me/");
    protected override string Mature => null;
    protected override string DefaultAuthor => "MyNovels";

    // У MyNovels собственный каталог. Та же пара номеров на Rulate ведёт к другой книге.
    protected override IEnumerable<string> ChapterSourceHosts => [SystemUrl.Host];

    protected override string GetId(Uri url)
    {
        if (url.Segments is [_, "book/", var segment, ..])
        {
            var id = segment.TrimEnd('/');
            if (id.Length > 0 && id.All(char.IsAsciiDigit)) return id;
        }

        throw new ArgumentException("Откройте книгу на MyNovels и вставьте ссылку на неё или на её главу.");
    }
}
