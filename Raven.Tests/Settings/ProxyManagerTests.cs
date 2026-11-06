using System.Net;
using StoreListings.Library;

namespace Raven.Tests.Settings;

/// <summary>For tests that change the process-wide <see cref="ProxyManager.Proxy"/>.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProxyManagerState
{
    public const string Name = "ProxyManager";
}

[Collection(ProxyManagerState.Name)]
public sealed class ProxyManagerTests : IDisposable
{
    private static readonly Uri s_target = new("https://example.com");
    private readonly IWebProxy? _previous = ProxyManager.Proxy;

    public void Dispose() => ProxyManager.Proxy = _previous;

    [Theory]
    [InlineData("127.0.0.1:8080", "http://127.0.0.1:8080/")]
    [InlineData(" http://proxy.example:3128/ ", "http://proxy.example:3128/")]
    [InlineData("https://proxy.example", "https://proxy.example/")]
    [InlineData("SOCKS5://10.0.0.5", "socks5://10.0.0.5:1080/")]
    [InlineData("socks4a://10.0.0.5:9050", "socks4a://10.0.0.5:9050/")]
    [InlineData("socks4://[::1]", "socks4://[::1]:1080/")]
    public void TryParseProxyUri_DefaultsTheSchemeAndSocksPort(string proxyUri, string address)
    {
        Assert.True(ProxyManager.TryParseProxyUri(proxyUri, out var parsed, out var credentials));
        Assert.Equal(address, parsed.AbsoluteUri);
        Assert.Null(credentials);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("http://")]
    [InlineData("ftp://host:21")]
    [InlineData("http://host:8080/path")]
    [InlineData("http://host:8080?x=1")]
    [InlineData("http://host:8080#x")]
    public void TryParseProxyUri_RejectsWhatDotNetCannotUse(string? proxyUri) =>
        Assert.False(ProxyManager.TryParseProxyUri(proxyUri, out _, out _));

    [Fact]
    public void TryParseProxyUri_TakesTheCredentialsOutOfTheUrl()
    {
        Assert.True(ProxyManager.TryParseProxyUri("socks5://me%40corp:p%3Ass@host:1080", out var address, out var credentials));

        Assert.Equal("socks5://host:1080/", address.AbsoluteUri);
        Assert.Equal(("me@corp", "p:ss"), (credentials!.UserName, credentials.Password));
    }

    [Fact]
    public void SetProxy_UsesTheUrlCredentials_UnlessGivenSome()
    {
        ProxyManager.SetProxy("http://url:pw@host:8080");
        Assert.Equal(new Uri("http://host:8080"), ProxyManager.Proxy!.GetProxy(s_target));
        Assert.Equal("pw", ProxyManager.Proxy.Credentials!.GetCredential(s_target, "Basic")!.Password);

        ProxyManager.SetProxy(new Uri("http://url:pw@host:8080"), new NetworkCredential("me", "given"));
        Assert.Equal("given", ProxyManager.Proxy.Credentials!.GetCredential(s_target, "Basic")!.Password);
    }

    [Fact]
    public void SetProxy_RejectsAnUnsupportedUrl_WithoutEchoingIt()
    {
        var error = Assert.Throws<ArgumentException>(() => ProxyManager.SetProxy("ftp://me:secret@host:21"));
        Assert.DoesNotContain("secret", error.Message);
    }

    [Fact]
    public void SharedProxy_ForwardsToTheCurrentProxyAndItsCredentials()
    {
        // SocketsHttpHandler reads Credentials once, so this object must follow later changes.
        var credentials = ProxyManager.SharedProxy.Credentials!;

        ProxyManager.SetProxy("http://host:8080", new NetworkCredential("me", "pw"));
        Assert.Equal(new Uri("http://host:8080"), ProxyManager.SharedProxy.GetProxy(s_target));
        Assert.Equal("pw", credentials.GetCredential(new Uri("http://host:8080"), "Basic")!.Password);

        ProxyManager.UseDirect();
        Assert.True(ProxyManager.SharedProxy.IsBypassed(s_target));
        Assert.Null(credentials.GetCredential(s_target, "Basic"));
    }
}
