using System.Net.Sockets;
using Raven.Core.Platform;

namespace Raven.Tests.Platform;

public class NetworkErrorsTests
{
    [Fact]
    public void DetectsHttpAndSocketErrors()
    {
        Assert.True(NetworkErrors.IsNetworkError(new HttpRequestException("x")));
        Assert.True(NetworkErrors.IsNetworkError(new SocketException()));
    }

    [Fact]
    public void AnErrorReplyFromTheServer_IsNotANetworkError() =>
        Assert.False(NetworkErrors.IsNetworkError(
            new HttpRequestException("Server error", null, System.Net.HttpStatusCode.InternalServerError)));

    [Fact]
    public void DetectsWrappedNetworkErrors() =>
        Assert.True(NetworkErrors.IsNetworkError(new Exception("outer", new Exception("mid", new HttpRequestException("x")))));

    [Fact]
    public void IgnoresOtherErrors() =>
        Assert.False(NetworkErrors.IsNetworkError(new InvalidOperationException("x")));
}
