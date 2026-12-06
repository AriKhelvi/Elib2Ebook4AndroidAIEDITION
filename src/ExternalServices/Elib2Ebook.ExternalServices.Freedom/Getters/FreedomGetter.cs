using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;

namespace Elib2Ebook.ExternalServices.Freedom.Getters;

public class FreedomGetter(BookGetterConfig config) : FreedomGetterBase(config)
{
    protected override Uri SystemUrl => new("https://ifreedom.su/");

    public override Task Authorize()
        => WordPressAuthorization.AuthorizeAsync(Config, SystemUrl, "/auth/", "iFreedom");

    public override Task AuthorizeBrowserSession()
        => WordPressAuthorization.ValidateBrowserSessionAsync(Config, SystemUrl, "/auth/", "iFreedom");
}
