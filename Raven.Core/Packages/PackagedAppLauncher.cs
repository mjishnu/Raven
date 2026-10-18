using Microsoft.Extensions.Logging;
using Windows.Management.Deployment;

namespace Raven.Core.Packages;

public enum PackagedLaunchFailure
{
    None = 0,
    PackageFamilyNameMissing,
    NotInstalled,
    NoAppEntries,
    LaunchFailed,
}

public sealed record PackagedLaunchResult(bool Success, string? LaunchedAppUserModelId, PackagedLaunchFailure FailureReason);

/// <summary>Starts an installed packaged app through its first app-list entry.</summary>
public sealed class PackagedAppLauncher(ILogger<PackagedAppLauncher> logger)
{
    public async Task<PackagedLaunchResult> TryLaunchAsync(string? packageFamilyName)
    {
        if (string.IsNullOrWhiteSpace(packageFamilyName))
            return new(false, null, PackagedLaunchFailure.PackageFamilyNameMissing);

        try
        {
            var package = FindPackage(packageFamilyName);
            if (package == null)
                return new(false, null, PackagedLaunchFailure.NotInstalled);

            var entries = await package.GetAppListEntriesAsync();
            var entry = entries.Count > 0 ? entries[0] : null;
            if (entry == null)
                return new(false, null, PackagedLaunchFailure.NoAppEntries);

            await entry.LaunchAsync();
            return new(true, entry.AppUserModelId, PackagedLaunchFailure.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Launching {PackageFamilyName} failed", packageFamilyName);
            return new(false, null, PackagedLaunchFailure.LaunchFailed);
        }
    }

    // A lookup that throws counts as "not installed", as it always has.
    private static Windows.ApplicationModel.Package? FindPackage(string packageFamilyName)
    {
        try
        {
            return new PackageManager().FindPackagesForUser(string.Empty, packageFamilyName).FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }
}
