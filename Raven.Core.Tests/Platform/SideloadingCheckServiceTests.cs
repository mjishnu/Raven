using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.Platform;

namespace Raven.Core.Tests.Platform;

public class SideloadingCheckServiceTests
{
    private const string PolicyKey = @"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\Appx";
    private const string LocalKey = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock";

    private static SideloadingCheckService Create(int osBuild = 26100, params (string Key, string Name, object Value)[] values) =>
        new(NullLogger<SideloadingCheckService>.Instance,
            (key, name) => values.FirstOrDefault(v => v.Key == key && v.Name == name).Value,
            osBuild);

    [Fact]
    public void TheGroupPolicy_WinsOverTheLocalSetting()
    {
        var service = Create(26100, (PolicyKey, "AllowAllTrustedApps", 0), (LocalKey, "AllowAllTrustedApps", 1));

        Assert.False(service.IsSideloadingEnabled());
    }

    [Fact]
    public void TheLocalSetting_IsUsed_WithoutAPolicy()
    {
        Assert.False(Create(26100, (LocalKey, "AllowAllTrustedApps", 0)).IsSideloadingEnabled());
        Assert.True(Create(26100, (LocalKey, "AllowAllTrustedApps", 1)).IsSideloadingEnabled());
    }

    [Theory]
    [InlineData(19040, false)]
    [InlineData(19041, true)]
    public void WithoutAnyKey_SideloadingFollowsTheOsBuild(int build, bool expected) =>
        Assert.Equal(expected, Create(build).IsSideloadingEnabled());

    [Fact]
    public void AnUnreadableRegistry_DoesNotBlockTheUser()
    {
        var service = new SideloadingCheckService(NullLogger<SideloadingCheckService>.Instance, (_, _) => throw new UnauthorizedAccessException(), 26100);

        Assert.True(service.IsSideloadingEnabled());
        Assert.True(service.IsDeveloperModeEnabled());
    }

    [Fact]
    public void DeveloperMode_IsOffByDefault_AndFollowsPolicyThenLocalSetting()
    {
        Assert.False(Create().IsDeveloperModeEnabled());
        Assert.True(Create(26100, (LocalKey, "AllowDevelopmentWithoutDevLicense", 1)).IsDeveloperModeEnabled());
        Assert.False(Create(26100, (PolicyKey, "AllowDevelopmentWithoutDevLicense", 0), (LocalKey, "AllowDevelopmentWithoutDevLicense", 1)).IsDeveloperModeEnabled());
    }
}
