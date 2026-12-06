using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elib2Ebook.ExternalServices.LibSocial;

namespace Elib2Ebook.DomainServices.Tests.Getters;

public sealed class LibSocialOAuthTests
{
    [Fact]
    public void EachBrowserAttemptUsesIndependentStateAndS256Pkce()
    {
        var first = LibSocialOAuth.CreateAuthorization("ranobelib.me");
        var second = LibSocialOAuth.CreateAuthorization("ranobelib.me");
        Assert.NotEqual(first.State, second.State);
        Assert.NotEqual(first.CodeVerifier, second.CodeVerifier);
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(first.CodeVerifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Contains("code_challenge=" + challenge, first.AuthorizationUri.Query);
        Assert.Contains("code_challenge_method=S256", first.AuthorizationUri.Query);
        Assert.Contains("iframe=false", first.AuthorizationUri.Query);
        Assert.DoesNotContain(first.CodeVerifier, first.AuthorizationUri.AbsoluteUri);
        Assert.DoesNotContain(first.State, first.ToString());
    }

    [Theory]
    [InlineData("https://ranobelib.me.evil.example/ru/front/auth/oauth/callback")]
    [InlineData("https://ranobelib.me:444/ru/front/auth/oauth/callback")]
    [InlineData("https://ranobelib.me/ru/front/auth/oauth/callback/extra")]
    [InlineData("https://user@ranobelib.me/ru/front/auth/oauth/callback")]
    [InlineData("http://ranobelib.me/ru/front/auth/oauth/callback")]
    public void CallbackMustMatchExactProtectedReturnAddress(string address)
    {
        var request = LibSocialOAuth.CreateAuthorization("ranobelib.me");
        Assert.Throws<InvalidOperationException>(() => LibSocialOAuth.ValidateCallback(request,
            new(address + "?code=secret-code&state=" + request.State)));
    }

    [Theory]
    [InlineData("&state=duplicate")]
    [InlineData("&code=duplicate")]
    [InlineData("&error=access_denied")]
    [InlineData("#fragment")]
    public void AmbiguousOrRejectedCallbackNeverExchangesCode(string suffix)
    {
        var request = LibSocialOAuth.CreateAuthorization("ranobelib.me");
        Assert.Throws<InvalidOperationException>(() => LibSocialOAuth.ValidateCallback(request,
            new(request.CallbackUri + "?code=secret-code&state=" + request.State + suffix)));
    }

    [Fact]
    public async Task WrongOrExpiredStateCausesNoNetworkRequest()
    {
        var handler = new Handler();
        using var client = new HttpClient(handler);
        var request = LibSocialOAuth.CreateAuthorization("mangalib.me");
        var callback = new Uri(request.CallbackUri + "?code=secret-code&state=" + request.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => LibSocialOAuth.ExchangeAsync(client,
            request with { State = "different" }, callback, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => LibSocialOAuth.ExchangeAsync(client,
            request with { CreatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-16) }, callback, CancellationToken.None));
        Assert.Null(handler.Body);
    }

    [Fact]
    public async Task SuccessfulCallbackExchangesCodeWithMatchingVerifierOnlyAtConfirmedEndpoint()
    {
        var handler = new Handler();
        using var client = new HttpClient(handler);
        var request = LibSocialOAuth.CreateAuthorization("mangalib.me");
        var token = await LibSocialOAuth.ExchangeAsync(client, request,
            new(request.CallbackUri + "?code=secret-code&state=" + request.State), CancellationToken.None);
        Assert.Equal("session-token", token);
        Assert.Equal(LibSocialOAuth.TokenEndpoint, handler.Url);
        using var body = JsonDocument.Parse(handler.Body);
        Assert.Equal(request.CodeVerifier, body.RootElement.GetProperty("code_verifier").GetString());
        Assert.Equal("secret-code", body.RootElement.GetProperty("code").GetString());
        Assert.Equal(request.CallbackUri.AbsoluteUri, body.RootElement.GetProperty("redirect_uri").GetString());
    }

    [Theory]
    [InlineData("v2.slashlib.me", "auth.hentaicdn.org", "hapi.hentaicdn.org")]
    [InlineData("mangalib.me", "auth.lib.social", "api.cdnlibs.org")]
    [InlineData("mangalib.org", "auth.lib.social", "api.cdnlibs.org")]
    [InlineData("ranobelib.me", "auth.lib.social", "api.cdnlibs.org")]
    [InlineData("hentailib.me", "auth.lib.social", "api.cdnlibs.org")]
    public async Task OAuthUsesOnlyTheApiAndAuthOriginAssignedToSelectedSite(string host, string auth, string api)
    {
        var request = LibSocialOAuth.CreateAuthorization(host);
        Assert.Equal(auth, request.AuthorizationUri.IdnHost);
        Assert.Equal(host, request.CallbackUri.IdnHost);
        var handler = new Handler();
        using var client = new HttpClient(handler);
        await LibSocialOAuth.ExchangeAsync(client, request,
            new(request.CallbackUri + "?code=test-code&state=" + request.State), CancellationToken.None);
        Assert.Equal($"https://{api}/api/auth/oauth/token", handler.Url);
    }

    [Theory]
    [InlineData("v2.shlib.life")]
    [InlineData("v2.slashlib.me.attacker.example")]
    [InlineData("hapi.hentaicdn.org")]
    [InlineData("unknown.example")]
    public void ServerOrMirrorCannotChooseAnArbitraryCredentialEndpoint(string host)
    {
        Assert.Throws<ArgumentException>(() => LibSocialOAuth.ApiOrigin(host));
        Assert.Throws<ArgumentException>(() => LibSocialOAuth.AuthOrigin(host));
        Assert.Throws<ArgumentException>(() => LibSocialOAuth.CreateAuthorization(host));
    }

    [Theory]
    [InlineData("{\"id\":42}", true)]
    [InlineData("{\"data\":{\"id\":42,\"preferences\":{}}}", true)]
    [InlineData("{\"data\":{\"id\":42},\"error\":null,\"errors\":[]}", true)]
    [InlineData("{\"data\":{\"id\":0}}", false)]
    [InlineData("{\"data\":{\"id\":-1}}", false)]
    [InlineData("{\"data\":{\"id\":\"42\"}}", false)]
    [InlineData("{\"data\":{\"id\":1.5}}", false)]
    [InlineData("{\"data\":{\"title\":\"Public book\"}}", false)]
    [InlineData("{\"data\":[{\"id\":42,\"title\":\"Public book\"}]}", false)]
    [InlineData("{\"error\":\"unauthorized\",\"id\":42}", false)]
    [InlineData("{\"errors\":[\"unauthorized\"],\"data\":{\"id\":42}}", false)]
    [InlineData("{\"success\":false,\"data\":{\"id\":42}}", false)]
    [InlineData("{\"data\":{\"id\":42,\"error\":\"unauthorized\"}}", false)]
    [InlineData("{\"toast\":[{\"message\":\"Вы не авторизованы\"}]}", false)]
    [InlineData("null", false)]
    [InlineData("[]", false)]
    [InlineData("<html>Access denied</html>", false)]
    [InlineData("{\"data\":", false)]
    public async Task ProfileValidationRequiresAccountIdentityFromConfirmedAuthEndpoint(string json, bool valid)
    {
        using var client = new HttpClient(new ProfileHandler(json));
        if (valid)
            Assert.Equal("42", await LibSocialOAuth.ValidateProfileAsync(client, "ranobelib.me", "private-token", CancellationToken.None));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => LibSocialOAuth.ValidateProfileAsync(client,
                "ranobelib.me", "private-token", CancellationToken.None));
    }

    [Theory]
    [InlineData("mangalib.me", "1")]
    [InlineData("mangalib.org", "1")]
    [InlineData("ranobelib.me", "3")]
    [InlineData("hentailib.me", "4")]
    [InlineData("v2.slashlib.me", "2")]
    public async Task ProfileRequestUsesSelectedSiteAndJsonWithoutChangingClientDefaults(string host, string siteId)
    {
        using var client = new HttpClient(new ProfileHandler("{\"data\":{\"id\":42}}", host, siteId));
        client.DefaultRequestHeaders.Referrer = new Uri("https://another.example/");
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html");
        client.DefaultRequestHeaders.Add("Site-Id", "previous-site");

        Assert.Equal("42", await LibSocialOAuth.ValidateProfileAsync(client, host, "private-token", CancellationToken.None));

        Assert.Equal("https://another.example/", client.DefaultRequestHeaders.Referrer.AbsoluteUri);
        Assert.Equal("text/html", Assert.Single(client.DefaultRequestHeaders.Accept).MediaType);
        Assert.Equal("previous-site", Assert.Single(client.DefaultRequestHeaders.GetValues("Site-Id")));
    }

    [Theory]
    [InlineData("https://api.cdnlibs.org/api")]
    [InlineData("https://api.cdnlibs.org/api/manga/42")]
    [InlineData("https://another.example/api/auth/me")]
    [InlineData("http://api.cdnlibs.org/api/auth/me")]
    public async Task RedirectedResponseNeverConfirmsProfileEvenWithPositiveIdentity(string finalUrl)
    {
        using var client = new HttpClient(new ProfileHandler("{\"data\":{\"id\":42}}", finalUrl: finalUrl));
        await Assert.ThrowsAsync<InvalidOperationException>(() => LibSocialOAuth.ValidateProfileAsync(client,
            "ranobelib.me", "private-token", CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResponseWithoutFinalRequestAddressNeverConfirmsProfile(bool requestWithoutAddress)
    {
        using var client = new HttpClient(new MissingRequestAddressHandler(requestWithoutAddress));
        await Assert.ThrowsAsync<InvalidOperationException>(() => LibSocialOAuth.ValidateProfileAsync(client,
            "ranobelib.me", "private-token", CancellationToken.None));
    }

    [Theory]
    [InlineData("text/html")]
    [InlineData("text/plain")]
    [InlineData(null)]
    public async Task NonJsonResponseNeverConfirmsProfileEvenWithPositiveIdentity(string mediaType)
    {
        using var client = new HttpClient(new ProfileHandler("{\"data\":{\"id\":42}}", mediaType: mediaType));
        await Assert.ThrowsAsync<InvalidOperationException>(() => LibSocialOAuth.ValidateProfileAsync(client,
            "ranobelib.me", "private-token", CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Redirect)]
    public async Task HttpFailureNeverConfirmsProfileOrExposesResponse(HttpStatusCode status)
    {
        using var client = new HttpClient(new ProfileHandler("{\"data\":{\"id\":42},\"details\":\"private-token\"}", status: status));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => LibSocialOAuth.ValidateProfileAsync(client,
            "ranobelib.me", "private-token", CancellationToken.None));
        Assert.Contains($"HTTP {(int)status}", error.Message);
        Assert.DoesNotContain("private-token", error.Message);
        if (status == HttpStatusCode.Forbidden)
        {
            Assert.Contains("Вход в браузере при этом может работать", error.Message);
            Assert.DoesNotContain("Завершите вход", error.Message);
        }
    }

    private sealed class ProfileHandler(string json, string host = "ranobelib.me", string siteId = "3",
        HttpStatusCode status = HttpStatusCode.OK, string mediaType = "application/json", string finalUrl = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(host == "v2.slashlib.me" ? "https://hapi.hentaicdn.org/api/auth/me"
                : "https://api.cdnlibs.org/api/auth/me", request.RequestUri.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization.Scheme);
            Assert.Equal("private-token", request.Headers.Authorization.Parameter);
            Assert.Equal(siteId, request.Headers.GetValues("Site-Id").Single());
            Assert.Equal($"https://{host}/", request.Headers.Referrer.AbsoluteUri);
            Assert.Equal("application/json", Assert.Single(request.Headers.Accept).MediaType);
            var content = new StringContent(json, Encoding.UTF8, mediaType ?? "application/json");
            if (mediaType == null) content.Headers.ContentType = null;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = content,
                RequestMessage = finalUrl == null ? request : new HttpRequestMessage(HttpMethod.Get, finalUrl)
            });
        }
    }

    private sealed class MissingRequestAddressHandler(bool requestWithoutAddress) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":{\"id\":42}}", Encoding.UTF8, "application/json"),
                RequestMessage = requestWithoutAddress ? new HttpRequestMessage() : null
            });
    }

    private sealed class Handler : HttpMessageHandler
    {
        public string Body, Url;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Url = request.RequestUri.AbsoluteUri;
            Body = await request.Content.ReadAsStringAsync(ct);
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"session-token\"}") };
        }
    }
}
