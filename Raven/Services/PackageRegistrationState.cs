using Microsoft.Windows.Management.Deployment;

namespace Raven.Services;

/// <summary>Reads pending (deferred) registrations through the Windows App SDK's deployment manager.</summary>
public sealed class PackageRegistrationState : IPackageRegistrationState
{
    public bool IsRegistrationPending(string packageFamilyName)
    {
        try
        {
            return PackageDeploymentManager.GetDefault().IsPackageRegistrationPending(packageFamilyName);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Unknown is treated as not pending: the update is offered as before.
            return false;
        }
    }
}
