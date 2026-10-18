using Microsoft.Extensions.Logging;
using Raven.Core.Packages;

namespace Raven.Core.Installation;

/// <summary>Installs MSIX/AppX packages through <see cref="AppPackageInstaller"/> (PackageManager, per user).</summary>
public sealed class MsixPackageInstaller(ILogger<MsixPackageInstaller> logger) : IPackageInstaller
{
    public Task InstallAsync(
        string mainPackagePath,
        IReadOnlyList<string> dependencyPaths,
        IProgress<int> progress,
        PackageInstallOptions options,
        CancellationToken cancellationToken
    )
    {
        var (forceAppShutdown, deferRegistration) = ToDeploymentFlags(options.Policy);

        return AppPackageInstaller.InstallAsync(
            mainPackagePath,
            dependencyPackagePaths: dependencyPaths,
            progress: new PercentProgress(progress),
            ignoreVersion: options.ForceUpdateFromAnyVersion,
            installDependenciesSeparately: options.InstallDependenciesSeparately,
            deferRegistration: deferRegistration,
            cancellationToken: cancellationToken,
            logger: logger,
            forceAppShutdown: forceAppShutdown
        );
    }

    public bool IsInstalled(string? packageFamilyName) => PackagedAppDiscovery.IsInstalled(packageFamilyName);

    internal static (bool ForceAppShutdown, bool DeferRegistration) ToDeploymentFlags(InstallPolicy policy) =>
        policy switch
        {
            InstallPolicy.DeferIfInUse => (ForceAppShutdown: false, DeferRegistration: true),
            _ => (ForceAppShutdown: true, DeferRegistration: false),
        };

    // Synchronous, so deployment progress isn't posted to whatever SynchronizationContext is current.
    private sealed class PercentProgress(IProgress<int> inner) : IProgress<AppPackageInstaller.InstallProgress>
    {
        public void Report(AppPackageInstaller.InstallProgress value) => inner.Report(value.Percent);
    }
}
