using Raven.Models;

namespace Raven.Tests.AppAdapters;

public sealed class VersionChoiceTests
{
    [Theory]
    [InlineData("x64", "x64", VersionKind.Native)]
    [InlineData("arm64", "arm64", VersionKind.Native)]
    [InlineData("x86", "x86", VersionKind.Native)]
    [InlineData("x86", "x64", VersionKind.Compatible)]
    [InlineData("x64", "arm64", VersionKind.Compatible)]
    [InlineData("neutral", "arm64", VersionKind.Universal)]
    public void Choices_PreserveOrderAndIdentifyArchitecture(string architecture, string device, VersionKind kind)
    {
        var first = new PackageVersionTarget("first", "1.0.0.0", architecture, "first.msix");
        var second = new PackageVersionTarget("second", "2.0.0.0", "neutral", "second.msix");
        var choices = VersionChoice.From([first, second], device, TestLocalizer.Instance);

        Assert.Equal([first, second], choices.Select(c => c.Target));
        Assert.True(choices[0].IsLatest);
        Assert.False(choices[1].IsLatest);
        Assert.Equal(kind, choices[0].Kind);
        Assert.Equal($"{architecture} · AppPage_Version_{kind}", choices[0].ArchText);
    }
}
