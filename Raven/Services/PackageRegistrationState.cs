using Microsoft.Windows.Management.Deployment;
using Windows.Management.Deployment;

namespace Raven.Services;

/// <summary>Reads pending (deferred) registrations through the Windows App SDK's deployment manager.</summary>
public sealed class PackageRegistrationState : IPackageRegistrationState
{
    public bool IsRegistrationPending(string packageFamilyName)
    {
        try
        {
            // The SDK implementation requires a full name, despite the Learn page naming a family.
            var packages = new PackageManager().FindPackagesForUser(string.Empty, packageFamilyName);
            var deployment = PackageDeploymentManager.GetDefault();
            return packages.Any(package => !package.IsFramework && !package.IsResourcePackage && !package.IsBundle
                && deployment.IsPackageRegistrationPending(package.Id.FullName));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Unknown is treated as not pending: the update is offered as before.
            return false;
        }
    }
}
