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

    // Bug 3: the DeploymentResult was dropped, so a deferred registration looked like a finished install.
    [Theory]
    [InlineData(true, false, InstallOutcome.Registered)]
    [InlineData(false, true, InstallOutcome.RegistrationDeferred)]
    [InlineData(true, true, InstallOutcome.Registered)]
    [InlineData(false, false, InstallOutcome.Registered)]
    public void TheOutcome_ComesFromDeploymentResultIsRegistered(bool isRegistered, bool deferRegistration, InstallOutcome expected) =>
        Assert.Equal(expected, MsixPackageInstaller.ToOutcome(isRegistered, deferRegistration));
}
