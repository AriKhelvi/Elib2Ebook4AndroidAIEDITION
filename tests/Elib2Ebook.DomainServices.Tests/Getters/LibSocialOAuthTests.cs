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
    [InlineData("{\"id\":42}", true)]
    [InlineData("{\"data\":{\"id\":42,\"preferences\":{}}}", true)]
    [InlineData("{\"data\":{\"id\":0}}", false)]
    [InlineData("{\"data\":{\"title\":\"Public book\"}}", false)]
    public async Task ProfileValidationRequiresAccountIdentityFromConfirmedAuthEndpoint(string json, bool valid)
    {
        using var client = new HttpClient(new ProfileHandler(json));
        if (valid)
            Assert.Equal("42", await LibSocialOAuth.ValidateProfileAsync(client, "ranobelib.me", "private-token", CancellationToken.None));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => LibSocialOAuth.ValidateProfileAsync(client,
                "ranobelib.me", "private-token", CancellationToken.None));
    }

    private sealed class ProfileHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("https://api.cdnlibs.org/api/auth/me", request.RequestUri.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization.Scheme);
            Assert.Equal("private-token", request.Headers.Authorization.Parameter);
            Assert.Equal("3", request.Headers.GetValues("Site-Id").Single());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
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
