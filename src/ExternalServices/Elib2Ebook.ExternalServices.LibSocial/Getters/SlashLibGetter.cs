using Elib2Ebook.DomainServices.Configs;

namespace Elib2Ebook.ExternalServices.LibSocial.Getters;

public class SlashLibGetter : MangaLibGetter
{
    public SlashLibGetter(BookGetterConfig config) : base(config) { }

    protected override Uri SystemUrl => new("https://v2.slashlib.me/");

    // /api/constants, imageServers: download/compress для site_ids=[2].
    // MangaLib использует другой CDN; относительный путь главы нельзя отправлять ему.
    protected override Uri ImagesHost => new("https://img3.hentaicdn.org/");

    protected override int SiteId => 2;
}
