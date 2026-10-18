using System.Diagnostics;
using Windows.Management.Deployment;

namespace Raven.Core.Packages;

/// <summary>
/// Synchronous install lookups and launching for <c>AppViewModel</c>. Everything else uses
/// <see cref="IInstalledPackages"/>; E5 moves the view model to it and C9 moves launching to a service.
/// </summary>
public static class PackagedAppDiscovery
{
    public enum LaunchFailureReason
    {
        None = 0,
        PackageFamilyNameMissing,
        NotInstalled,
        NoAppEntries,
        LaunchFailed,
    }

    public static string? GetInstalledVersion(string? packageFamilyName)
    {
        if (string.IsNullOrWhiteSpace(packageFamilyName))
            return null;

        return InstalledPackages.Find(packageFamilyName)?.Version.ToString();
    }

    public sealed record PackagedLaunchResult(
        bool Success,
        string? LaunchedAppUserModelId,
        LaunchFailureReason FailureReason
    );

    public static bool IsInstalled(string? packageFamilyName)
    {
        if (string.IsNullOrWhiteSpace(packageFamilyName))
            return false;

        return InstalledPackages.Find(packageFamilyName) != null;
    }

    public static async Task<PackagedLaunchResult> TryLaunchDetailedAsync(string? packageFamilyName)
    {
        if (string.IsNullOrWhiteSpace(packageFamilyName))
        {
            return new PackagedLaunchResult(
                Success: false,
                LaunchedAppUserModelId: null,
                FailureReason: LaunchFailureReason.PackageFamilyNameMissing
            );
        }

        try
        {
            var pkg = FindPackageByFamilyName(packageFamilyName);
            if (pkg == null)
            {
                return new PackagedLaunchResult(
                    Success: false,
                    LaunchedAppUserModelId: null,
                    FailureReason: LaunchFailureReason.NotInstalled
                );
            }

            var entries = await pkg.GetAppListEntriesAsync();
            var entry = entries.Count > 0 ? entries[0] : null;
            if (entry == null)
            {
                return new PackagedLaunchResult(
                    Success: false,
                    LaunchedAppUserModelId: null,
                    FailureReason: LaunchFailureReason.NoAppEntries
                );
            }

            await entry.LaunchAsync();
            return new PackagedLaunchResult(
                Success: true,
                LaunchedAppUserModelId: entry.AppUserModelId,
                FailureReason: LaunchFailureReason.None
            );
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            return new PackagedLaunchResult(
                Success: false,
                LaunchedAppUserModelId: null,
                FailureReason: LaunchFailureReason.LaunchFailed
            );
        }
    }

    private static Windows.ApplicationModel.Package? FindPackageByFamilyName(string packageFamilyName)
    {
        try
        {
            var pm = new PackageManager();
            return pm.FindPackagesForUser(string.Empty, packageFamilyName).FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }
}
