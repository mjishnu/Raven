namespace Raven.Core.Installation;

/// <summary>Installs MSIX/AppX packages for the current user.</summary>
public interface IPackageInstaller
{
    /// <param name="progress">Install progress, 0–100.</param>
    Task InstallAsync(
        string mainPackagePath,
        IReadOnlyList<string> dependencyPaths,
        IProgress<int> progress,
        PackageInstallOptions options,
        CancellationToken cancellationToken
    );

    bool IsInstalled(string? packageFamilyName);
}
