using System.Net;
using StoreListings.Library;

namespace Raven.Tests.Settings;

[Collection(ProxyManagerState.Name)]
public sealed class ProxyServiceTests : IDisposable
{
    private readonly IWebProxy? _previous = ProxyManager.Proxy;

    public void Dispose() => ProxyManager.Proxy = _previous;

    [Theory]
    [InlineData("  http://proxy.example:3128/  ", "http://proxy.example:3128")]
    [InlineData("127.0.0.1:8080", "http://127.0.0.1:8080")]
    [InlineData("socks5://127.0.0.1", "socks5://127.0.0.1:1080")]
    public void Normalize_SavesTheUrlAsSchemeHostAndPort(string typed, string expected)
    {
        var config = ProxyService.Normalize(new(ProxyMode.Custom, typed));

        Assert.Equal(expected, config.Url);
        Assert.Null(config.Username);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("ftp://host:21")]
    public void Normalize_RejectsAMissingOrInvalidCustomUrl(string? typed) =>
        Assert.Throws<FormatException>(() => ProxyService.Normalize(new(ProxyMode.Custom, typed)));

    [Fact]
    public void Normalize_DoesNotCheckTheUrlForOtherModes()
    {
        var config = ProxyService.Normalize(new(ProxyMode.System, " ftp://host:21 ", " ", "secret"));

        Assert.Equal(new ProxyConfig(ProxyMode.System, "ftp://host:21"), config);
    }

    [Fact]
    public void Normalize_MovesCredentialsOutOfTheUrl()
    {
        Assert.Equal(
            new ProxyConfig(ProxyMode.Custom, "http://host:8080", "me@corp", "p:ss"),
            ProxyService.Normalize(new(ProxyMode.Custom, "http://me%40corp:p%3Ass@host:8080")));
        Assert.Equal(
            new ProxyConfig(ProxyMode.Custom, "socks4://host:1080", "me"),
            ProxyService.Normalize(new(ProxyMode.Custom, "socks4://me@host")));
    }

    [Fact]
    public void Normalize_PrefersTheTypedCredentials_AndDropsAPasswordWithoutUser()
    {
        Assert.Equal(
            new ProxyConfig(ProxyMode.Custom, "http://host:8080", "typed", "secret"),
            ProxyService.Normalize(new(ProxyMode.Custom, "http://url:pw@host:8080", " typed ", "secret")));
        Assert.Null(ProxyService.Normalize(new(ProxyMode.Custom, "http://host:8080", "", "secret")).Password);
    }

    [Fact]
    public void ToString_LeavesOutThePassword() =>
        Assert.DoesNotContain("secret", new ProxyConfig(ProxyMode.Custom, "http://host:8080", "me", "secret").ToString());

    [Fact]
    public void Apply_PointsProxyManagerAtTheMode()
    {
        var target = new Uri("https://example.com");

        ProxyService.Apply(new(ProxyMode.Custom, "socks5://host:1080", "me", "pw"));
        Assert.Equal(new Uri("socks5://host:1080"), ProxyManager.Proxy!.GetProxy(target));
        Assert.Equal("pw", ProxyManager.Proxy.Credentials!.GetCredential(target, "Basic")!.Password);

        ProxyService.Apply(new(ProxyMode.None));
        Assert.True(ProxyManager.IsDirect);

        ProxyService.Apply(new(ProxyMode.System));
        Assert.Same(HttpClient.DefaultProxy, ProxyManager.Proxy);
    }
}
