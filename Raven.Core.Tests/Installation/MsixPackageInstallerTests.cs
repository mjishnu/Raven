using Raven.Core.Installation;

namespace Raven.Core.Tests.Installation;

public class MsixPackageInstallerTests
{
    [Fact]
    public void ForceShutdown_ClosesRunningAppsAndDoesNotDefer() =>
        Assert.Equal((ForceAppShutdown: true, DeferRegistration: false), MsixPackageInstaller.ToDeploymentFlags(InstallPolicy.ForceShutdown));

    [Fact]
    public void DeferIfInUse_NeverClosesRunningApps() =>
        Assert.Equal((ForceAppShutdown: false, DeferRegistration: true), MsixPackageInstaller.ToDeploymentFlags(InstallPolicy.DeferIfInUse));
}
