using System.Runtime.InteropServices;
using Raven.Core.Installation;

namespace Raven.Core.Tests.Installation;

public class DeploymentErrorsTests
{
    private static COMException Com(uint hr, string message = "x") => new(message, unchecked((int)hr));

    [Fact]
    public void FindsDirectAndWrappedComExceptions()
    {
        var com = Com(0x80073CF9);
        Assert.Same(com, DeploymentErrors.TryGetDeploymentCOMException(com));
        Assert.Same(com, DeploymentErrors.TryGetDeploymentCOMException(new InvalidOperationException("wrap", com)));
        Assert.Null(DeploymentErrors.TryGetDeploymentCOMException(new Exception("x")));
        Assert.Null(DeploymentErrors.TryGetDeploymentCOMException(null));
    }

    [Fact]
    public void ClassifiesAdminRequired()
    {
        Assert.True(DeploymentErrors.IsAdminRequired(Com(0x80073D28)));
        Assert.False(DeploymentErrors.IsAdminRequired(Com(0x80073CF9)));
    }

    [Fact]
    public void ClassifiesNewerOrSameVersionAsForceInstallable()
    {
        Assert.True(DeploymentErrors.IsForceInstallable(Com(0x80073D06)));
        Assert.True(DeploymentErrors.IsForceInstallable(new InvalidOperationException("wrap", Com(0x80073D06))));
        Assert.False(DeploymentErrors.IsForceInstallable(Com(0x80073CF9)));
    }

    [Fact]
    public void ClassifiesDependencyProvidedButNotUsed()
    {
        Assert.True(DeploymentErrors.IsDependencyProvidedButNotUsedError(Com(0x80073CF3, "Package X was provided but not used.")));
        Assert.False(DeploymentErrors.IsDependencyProvidedButNotUsedError(Com(0x80073CF3, "other")));
    }

    [Fact]
    public void ParseBlockingProcesses_ExtractsDistinctPackageNames()
    {
        var ex = new Exception(
            "Deployment failed with HRESULT: 0x80073D02. The package could not be installed because resources it modifies are currently in use. "
            + "error 0x80073D02: Unable to install because the following apps need to be closed "
            + "Contoso.App_1.2.3.0_x64__8wekyb3d8bbwe Contoso.App_1.2.3.0_x64__8wekyb3d8bbwe Fabrikam.Tool_2.0.0.0_neutral__abcdefghjk123.");

        Assert.Equal(["Contoso.App", "Fabrikam.Tool"], DeploymentErrors.ParseBlockingProcesses(ex));
    }

    [Fact]
    public void ParseBlockingProcesses_ReturnsEmptyWhenNoneListed() =>
        Assert.Empty(DeploymentErrors.ParseBlockingProcesses(new Exception("no packages here")));
}
