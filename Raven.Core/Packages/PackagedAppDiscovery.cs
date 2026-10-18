namespace Raven.Core.Packages;

/// <summary>
/// Synchronous install lookups for <c>AppViewModel</c>. Everything else uses
/// <see cref="IInstalledPackages"/>; E5 moves the view model to it. Launching is <see cref="PackagedAppLauncher"/>.
/// </summary>
public static class PackagedAppDiscovery
{
    public static string? GetInstalledVersion(string? packageFamilyName)
    {
        if (string.IsNullOrWhiteSpace(packageFamilyName))
            return null;

        return InstalledPackages.Find(packageFamilyName)?.Version.ToString();
    }

    public static bool IsInstalled(string? packageFamilyName)
    {
        if (string.IsNullOrWhiteSpace(packageFamilyName))
            return false;

        return InstalledPackages.Find(packageFamilyName) != null;
    }
}
