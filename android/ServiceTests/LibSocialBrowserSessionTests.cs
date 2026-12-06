using System.Text.Json;
using E2E.Droid.Services;

namespace ServiceTests;

public sealed class LibSocialBrowserSessionTests
{
    [Theory]
    [InlineData("ranobelib.me")]
    [InlineData("mangalib.me")]
    [InlineData("mangalib.org")]
    [InlineData("hentailib.me")]
    [InlineData("v2.slashlib.me")]
    public void StartsAtOfficialSiteEntryAndCaptureIsRestrictedToItsOrigin(string host)
    {
        Assert.Equal($"https://{host}/ru/front/auth", LibSocialBrowserSession.StartUri(host).AbsoluteUri);
        var script = LibSocialBrowserSession.CreateCaptureScript(host);
        Assert.Contains("location.origin !== " + JsonSerializer.Serialize("https://" + host), script);
        Assert.Contains("localStorage.getItem('auth')", script);
        Assert.Contains("auth.token.access_token", script);
        Assert.DoesNotContain("__EXPECTED_ORIGIN__", script);
        Assert.DoesNotContain("document.cookie", script);
        Assert.DoesNotContain("auth.lib.social", script);
        Assert.DoesNotContain("client_id", script);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://ranobelib.me")]
    [InlineData("ranobelib.me:443")]
    [InlineData("www.ranobelib.me")]
    [InlineData("auth.lib.social")]
    [InlineData("api.cdnlibs.org")]
    [InlineData("ranobelib.me.evil.example")]
    [InlineData("reader@ranobelib.me")]
    [InlineData("ranobelib.me/path")]
    [InlineData("RanobeLib.me")]
    [InlineData("ranobelib.me\n")]
    [InlineData("ranobelib.me\";alert(1)//")]
    public void UntrustedOriginsCannotBeUsedAsStartOrInjectedIntoScript(string host)
    {
        Assert.Throws<InvalidOperationException>(() => LibSocialBrowserSession.StartUri(host));
        Assert.Throws<InvalidOperationException>(() => LibSocialBrowserSession.CreateCaptureScript(host));
        Assert.False(LibSocialBrowserSession.CanCapturePage(new("https://ranobelib.me/"), host));
    }

    [Theory]
    [InlineData("https://ranobelib.me/", true)]
    [InlineData("https://ranobelib.me:443/ru", true)]
    [InlineData("https://ranobelib.me/ru/book/123?code=public-book", true)]
    [InlineData("https://ranobelib.me/ru/authors", true)]
    [InlineData("https://ranobelib.me/authorship", true)]
    [InlineData("https://ranobelib.me/ru/front/auth", false)]
    [InlineData("https://ranobelib.me/ru/front/auth/", false)]
    [InlineData("https://ranobelib.me/ru/front/auth/oauth/callback?code=private&state=private", false)]
    [InlineData("https://ranobelib.me/auth", false)]
    [InlineData("https://ranobelib.me/auth/login", false)]
    [InlineData("https://ranobelib.me/ru/front/%61uth/oauth/callback", false)]
    [InlineData("https://ranobelib.me/RU/FRONT/AUTH/oauth/callback", false)]
    [InlineData("https://auth.lib.social/", false)]
    [InlineData("https://mangalib.me/", false)]
    [InlineData("https://www.ranobelib.me/", false)]
    [InlineData("https://ranobelib.me.evil.example/", false)]
    [InlineData("https://reader@ranobelib.me/", false)]
    [InlineData("https://ranobelib.me:444/", false)]
    [InlineData("http://ranobelib.me/", false)]
    public void CaptureRequiresReturnToRealSiteAfterAuthCallback(string address, bool allowed)
        => Assert.Equal(allowed, LibSocialBrowserSession.CanCapturePage(new(address), "ranobelib.me"));

    [Fact]
    public void RelativeAndMissingCurrentPageCannotBeCaptured()
    {
        Assert.False(LibSocialBrowserSession.CanCapturePage(null, "ranobelib.me"));
        Assert.False(LibSocialBrowserSession.CanCapturePage(new("/ru", UriKind.Relative), "ranobelib.me"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("\"null\"")]
    public void MissingCurrentTokenIsNotAnAuthenticatedSession(string result)
        => Assert.Null(LibSocialBrowserSession.ParseCaptureResult(result));

    [Fact]
    public void RawAndJsonQuotedMauiResultsReturnTheSameToken()
    {
        const string token = "synthetic-token.part/part+part=part";
        Assert.Equal(token, LibSocialBrowserSession.ParseCaptureResult(token));
        Assert.Equal(token, LibSocialBrowserSession.ParseCaptureResult(JsonSerializer.Serialize(token)));
        Assert.Equal(token, LibSocialBrowserSession.ParseCaptureResult(" \n" + JsonSerializer.Serialize(token) + "\n"));
    }

    [Theory]
    [InlineData("__E2E_LIBSOCIAL_INVALID_SESSION__")]
    [InlineData("\"__E2E_LIBSOCIAL_INVALID_SESSION__\"")]
    [InlineData("{\"token\":\"secret-not-a-string-result\"}")]
    [InlineData("[\"secret-not-a-string-result\"]")]
    [InlineData("true")]
    [InlineData("42")]
    [InlineData("\"broken-secret")]
    [InlineData("\"secret\" trailing")]
    [InlineData("secret with spaces")]
    [InlineData("secret\nheader")]
    [InlineData("\"secret\\u0001value\"")]
    [InlineData("<html>secret</html>")]
    [InlineData("secret\\value")]
    public void InvalidResultsHaveConstantSafeErrorWithoutSecretValues(string result)
    {
        var error = Assert.Throws<InvalidOperationException>(() => LibSocialBrowserSession.ParseCaptureResult(result));
        Assert.Equal("Не удалось прочитать текущий сеанс LibSocial. Завершите вход на сайте и повторите захват.", error.Message);
        Assert.DoesNotContain("secret", error.ToString());
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void TokenAndRawResponseLimitsAreMeasuredInUtf8Bytes()
    {
        var limit = new string('x', LibSocialBrowserSession.MaximumTokenBytes);
        Assert.Equal(limit, LibSocialBrowserSession.ParseCaptureResult(limit));
        Assert.Equal(limit, LibSocialBrowserSession.ParseCaptureResult(JsonSerializer.Serialize(limit)));
        Assert.Throws<InvalidOperationException>(() => LibSocialBrowserSession.ParseCaptureResult(limit + "x"));
        var unicode = new string('я', LibSocialBrowserSession.MaximumTokenBytes / 2 + 1);
        Assert.Throws<InvalidOperationException>(() => LibSocialBrowserSession.ParseCaptureResult(unicode));
        Assert.Throws<InvalidOperationException>(() => LibSocialBrowserSession.ParseCaptureResult(new string('x', LibSocialBrowserSession.MaximumRawBytes + 1)));
        Assert.Throws<InvalidOperationException>(() => LibSocialBrowserSession.ParseCaptureResult(new string('я', LibSocialBrowserSession.MaximumRawBytes / 2 + 1)));
    }
}
