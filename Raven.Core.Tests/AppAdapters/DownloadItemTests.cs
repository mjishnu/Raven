using System.Runtime.InteropServices;
using Raven.Core.Installation;
using Raven.Models;

namespace Raven.Core.Tests.AppAdapters;

public sealed class DownloadItemTests
{
    [Fact]
    public void DeploymentError_KeepsItsClassification_AfterBeingStored()
    {
        const int conflictingPackage = DeploymentErrors.ERROR_INSTALL_CONFLICTING_PACKAGE;
        var item = new DownloadItem
        {
            LastInstallError = new PackageDeploymentException(
                conflictingPackage,
                0x1234,
                "A higher version of this package is already installed.",
                new COMException("Install failed.", conflictingPackage)
            ),
        };

        // LastInstallError is rebuilt from the persisted copy on every read.
        var restored = Assert.IsType<PackageDeploymentException>(item.LastInstallError);
        Assert.Equal(conflictingPackage, restored.OuterHResult);
        Assert.Equal(0x1234, restored.ExtendedHResult);
        Assert.Equal("A higher version of this package is already installed.", restored.Message);
        Assert.True(DeploymentErrors.IsForceInstallable(restored));
    }
}
