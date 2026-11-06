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
    [InlineData("http://alice:secret@extra@host:8080")]
    [InlineData("http://alice:sec#ret@host:8080")]
    [InlineData("http://alice:sec/ret@host:8080")]
    [InlineData("http://alice:sec?ret@host:8080")]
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

    [Theory]
    [InlineData(ProxyMode.System)]
    [InlineData(ProxyMode.None)]
    public void Normalize_MovesCredentialsOutOfInactiveDraftUrls(ProxyMode mode)
    {
        Assert.Equal(
            new ProxyConfig(mode, "http://host:8080", "me@corp", "p:ss"),
            ProxyService.Normalize(new(mode, " http://me%40corp:p%3Ass@host:8080 ")));
        Assert.Equal(
            new ProxyConfig(mode, "ftp://unfinished host:bad", "me", "secret"),
            ProxyService.Normalize(new(mode, "ftp://me:secret@unfinished host:bad")));
        Assert.Equal(
            new ProxyConfig(mode, "host:8080", "me", "secret"),
            ProxyService.Normalize(new(mode, "me:secret@host:8080")));
        Assert.Equal(
            new ProxyConfig(mode, "//host:8080", "me", "secret"),
            ProxyService.Normalize(new(mode, "//me:secret@host:8080")));
    }

    [Theory]
    [InlineData(ProxyMode.System)]
    [InlineData(ProxyMode.None)]
    public void Normalize_InactiveDraftsPreferTypedCredentials(ProxyMode mode)
    {
        Assert.Equal(
            new ProxyConfig(mode, "http://host:8080", "typed", "typed-secret"),
            ProxyService.Normalize(new(mode, "http://url:pw@host:8080", " typed ", "typed-secret")));
    }

    [Theory]
    [InlineData(ProxyMode.System)]
    [InlineData(ProxyMode.None)]
    [InlineData(ProxyMode.Custom)]
    public void ToString_RemovesInlineCredentialsEvenBeforeNormalization(ProxyMode mode)
    {
        Assert.Equal($"{mode} http://host:8080", new ProxyConfig(mode, "http://alice:secret@host:8080").ToString());
        Assert.Equal($"{mode} ftp://unfinished host:bad", new ProxyConfig(mode, "ftp://alice:secret@unfinished host:bad").ToString());
        Assert.Equal($"{mode} //host:8080", new ProxyConfig(mode, " //alice:secret@host:8080 ").ToString());
    }

    [Theory]
    [InlineData("http://alice:sec#ret@proxy:8080", "http://proxy:8080")]
    [InlineData("http://alice:sec/ret@proxy:8080", "http://proxy:8080")]
    [InlineData("http://alice:sec?ret@proxy:8080", "http://proxy:8080")]
    [InlineData("alice:sec://ret@proxy:8080", "proxy:8080")]
    public void ToString_RemovesMalformedInlineCredentialsInEveryMode(string url, string sanitized)
    {
        foreach (var mode in Enum.GetValues<ProxyMode>())
            Assert.Equal($"{mode} {sanitized}", new ProxyConfig(mode, url).ToString());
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
