using E2E.Droid.Services;

namespace ServiceTests;

public sealed class BrowserAuthorizationConfirmationTests
{
    private static readonly Uri Callback = new("https://id.litnet.com/auth/l-audio/callback");

    [Fact]
    public void CallbackWaitsForExplicitConfirmationAndCanOnlyBeConsumedOnce()
    {
        var gate = new BrowserAuthorizationConfirmation(Callback);
        var result = new Uri(Callback + "?code=private-code&state=private-state");
        Assert.Null(gate.Confirm());
        Assert.True(gate.ReceiveCallback(result));
        Assert.True(gate.IsReady);
        Assert.DoesNotContain("private", gate.ToString());
        Assert.Same(result, gate.Confirm());
        Assert.False(gate.IsReady);
        Assert.Null(gate.Confirm());
    }

    [Theory]
    [InlineData("http://id.litnet.com/auth/l-audio/callback")]
    [InlineData("https://id.litnet.com:444/auth/l-audio/callback")]
    [InlineData("https://id.litnet.com.evil.example/auth/l-audio/callback")]
    [InlineData("https://reader@id.litnet.com/auth/l-audio/callback")]
    [InlineData("https://id.litnet.com/auth/l-audio/callback/extra")]
    [InlineData("https://id.litnet.com/auth/l-audio/callback#token")]
    public void OtherOriginsAndPathsCannotBecomeConfirmed(string url)
    {
        var gate = new BrowserAuthorizationConfirmation(Callback);
        Assert.False(gate.ReceiveCallback(new(url)));
        Assert.Null(gate.Confirm());
    }

    [Fact]
    public void CancellationDiscardsPendingCallbackAndRejectsLateNavigation()
    {
        var gate = new BrowserAuthorizationConfirmation(Callback);
        Assert.True(gate.ReceiveCallback(Callback));
        gate.Cancel();
        Assert.Null(gate.Confirm());
        Assert.False(gate.ReceiveCallback(Callback));
    }

    [Fact]
    public void LeavingCallbackDiscardsPreviousAttempt()
    {
        var gate = new BrowserAuthorizationConfirmation(Callback);
        Assert.True(gate.ReceiveCallback(Callback));
        gate.ClearPending();
        Assert.Null(gate.Confirm());
    }
}
