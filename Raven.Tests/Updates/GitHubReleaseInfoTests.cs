namespace Raven.Tests.Updates;

public sealed class GitHubReleaseInfoTests
{
    [Fact]
    public void UnknownVersions_DoNotOfferAnUnverifiableUpdate()
    {
        Assert.True(new GitHubReleaseInfo("bad", null, new Version(1, 0), "app.zip", "https://example.invalid").IsUpToDate);
        Assert.True(new GitHubReleaseInfo("v2.0", new Version(2, 0), null, "app.zip", "https://example.invalid").IsUpToDate);
    }

    [Fact]
    public void StableRelease_ReplacesSameNumberPrerelease_WithoutOfferingPrereleases()
    {
        var stable = new GitHubReleaseInfo("v2.0", new Version(2, 0), new Version(2, 0), "app.zip", "https://example.invalid", IsCurrentPreRelease: true);
        Assert.False(stable.IsUpToDate);
        Assert.True((stable with { IsPreRelease = true }).IsUpToDate);
        Assert.True((stable with { IsCurrentPreRelease = false }).IsUpToDate);
    }
}
