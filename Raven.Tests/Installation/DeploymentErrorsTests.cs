using System.Runtime.InteropServices;
using Raven.Core.Installation;
using Raven.Core.Jobs;

namespace Raven.Tests.Installation;

public class DeploymentErrorsTests
{
    private static COMException Com(uint hr, string message = "x") => new(message, unchecked((int)hr));

    private static PackageDeploymentException Typed(uint hr, string message = "x") =>
        new(unchecked((int)hr), unchecked((int)hr), message);

    /// <summary>Every shape the deployer or persistence produces for one deployment HRESULT.</summary>
    private static IEnumerable<Exception> Shapes(uint hr, string message = "x")
    {
        yield return Com(hr, message);
        yield return new InvalidOperationException(message, Com(hr, message));
        yield return Typed(hr, message);
        yield return new PackageDeploymentException(unchecked((int)hr), null, message, Com(hr, message));
        yield return InstallFailureInfo.FromException(Typed(hr, message), PackageJobStage.Install).ToException();
    }

    [Fact]
    public void FindsTheDeploymentHResultOfEveryShape()
    {
        Assert.All(Shapes(0x80073CF9), error => Assert.Equal(unchecked((int)0x80073CF9), DeploymentErrors.TryGetDeploymentHResult(error)));
        Assert.Equal(unchecked((int)0x80073D06), DeploymentErrors.TryGetDeploymentHResult(
            new PackageDeploymentException(unchecked((int)0x80073D06), null, "x", Com(0x80073CF9))));
        Assert.Null(DeploymentErrors.TryGetDeploymentHResult(new Exception("x")));
        Assert.Null(DeploymentErrors.TryGetDeploymentHResult(null));
    }

    [Fact]
    public void ClassifiesAdminRequired()
    {
        Assert.All(Shapes(0x80073D28), error => Assert.True(DeploymentErrors.IsAdminRequired(error)));
        Assert.All(Shapes(0x80073CF9), error => Assert.False(DeploymentErrors.IsAdminRequired(error)));
    }

    [Fact]
    public void ClassifiesNewerOrSameVersionAsForceInstallable()
    {
        Assert.All(Shapes(0x80073D06), error => Assert.True(DeploymentErrors.IsForceInstallable(error)));
        Assert.All(Shapes(0x80073CF9), error => Assert.False(DeploymentErrors.IsForceInstallable(error)));
    }

    [Fact]
    public void ClassifiesDependencyProvidedButNotUsed()
    {
        Assert.All(Shapes(0x80073CF3, "Package X was provided but not used."),
            error => Assert.True(DeploymentErrors.IsDependencyProvidedButNotUsedError(error)));
        Assert.All(Shapes(0x80073CF3, "other"), error => Assert.False(DeploymentErrors.IsDependencyProvidedButNotUsedError(error)));
        Assert.All(Shapes(0x80073CF9, "Package X was provided but not used."),
            error => Assert.False(DeploymentErrors.IsDependencyProvidedButNotUsedError(error)));
    }

    [Fact]
    public void ClassifiesPackagesInUse_EvenWithoutListedPackages()
    {
        Assert.All(Shapes(0x80073D02, "no packages listed"), error =>
        {
            Assert.True(DeploymentErrors.IsPackagesInUse(error));
            Assert.Empty(DeploymentErrors.ParseBlockingProcesses(error));
        });
        Assert.All(Shapes(0x80073CF9), error => Assert.False(DeploymentErrors.IsPackagesInUse(error)));
        Assert.True(DeploymentErrors.IsPackagesInUse(
            new PackageDeploymentException(unchecked((int)0x80073CF9), unchecked((int)0x80073D02), "x")));
    }

    [Fact]
    public void ParseBlockingProcesses_IgnoresPackagesNamedByOtherFailures() =>
        Assert.All(
            Shapes(0x80073CF3, "Windows cannot install package Contoso.App_1.2.3.0_x86__8wekyb3d8bbwe because this package depends on a framework that could not be found."),
            error => Assert.Empty(DeploymentErrors.ParseBlockingProcesses(error)));

    [Theory]
    [InlineData(0x80073D28)]
    [InlineData(0x80073D06)]
    [InlineData(0x80073D02)]
    [InlineData(0x80073CF3)]
    public void UnrelatedExceptionsWithAMatchingHResult_AreNotDeploymentFailures(uint hr)
    {
        foreach (var error in new Exception[]
        {
            new("was provided but not used") { HResult = unchecked((int)hr) },
            new IOException("was provided but not used", unchecked((int)hr)),
            new InvalidOperationException("was provided but not used") { HResult = unchecked((int)hr) },
        })
        {
            Assert.False(DeploymentErrors.IsAdminRequired(error));
            Assert.False(DeploymentErrors.IsForceInstallable(error));
            Assert.False(DeploymentErrors.IsDependencyProvidedButNotUsedError(error));
            Assert.False(DeploymentErrors.IsPackagesInUse(error));
        }
    }

    [Fact]
    public void ParseBlockingProcesses_ExtractsDistinctPackageNames()
    {
        var ex = Typed(0x80073D02,
            "Deployment failed with HRESULT: 0x80073D02. The package could not be installed because resources it modifies are currently in use. "
            + "error 0x80073D02: Unable to install because the following apps need to be closed "
            + "Contoso.App_1.2.3.0_x64__8wekyb3d8bbwe Contoso.App_1.2.3.0_x64__8wekyb3d8bbwe Fabrikam.Tool_2.0.0.0_neutral__abcdefghjk123.");

        Assert.Equal(["Contoso.App", "Fabrikam.Tool"], DeploymentErrors.ParseBlockingProcesses(ex));
    }

    [Fact]
    public void ParseBlockingProcesses_ReturnsEmptyWhenNoneListed() =>
        Assert.Empty(DeploymentErrors.ParseBlockingProcesses(Typed(0x80073D02, "no packages here")));
}
