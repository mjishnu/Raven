namespace Raven.Core.Packages;

/// <summary>
/// Whether an update is staged for a package but waits for the app to close before it registers
/// (a deferred install, by this run or an earlier one). The UI host implements it with the Windows App
/// SDK's <c>PackageDeploymentManager.IsPackageRegistrationPending</c>, which Core can't reference.
/// </summary>
public interface IPackageRegistrationState
{
    bool IsRegistrationPending(string packageFamilyName);
}
