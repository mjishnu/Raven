namespace Raven.Core.Installation;

/// <summary>Installs MSIX/AppX packages for the current user.</summary>
public interface IPackageInstaller
{
    /// <param name="progress">Install progress, 0–100.</param>
    /// <returns>Whether the new version is registered now or staged until the app next starts.</returns>
    Task<InstallOutcome> InstallAsync(
        string mainPackagePath,
        IReadOnlyList<string> dependencyPaths,
        IProgress<int> progress,
        PackageInstallOptions options,
        CancellationToken cancellationToken
    );

    /// <summary>The installed version of the package family, or null when it isn't installed.</summary>
    Task<Version?> GetInstalledVersionAsync(string? packageFamilyName, CancellationToken cancellationToken);
}
