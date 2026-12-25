using Microsoft.Extensions.Logging;
using Raven.Core.Packages;
using Windows.Management.Deployment;

namespace Raven.Core.Installation;

/// <summary>
/// Installs MSIX/AppX packages for the current user through <see cref="PackageManager"/>. Whether
/// running apps are closed or the registration is deferred comes only from the request's
/// <see cref="InstallPolicy"/>.
/// </summary>
public sealed class MsixPackageInstaller(ILogger<MsixPackageInstaller> logger, IInstalledPackages installed, PackageDeployer deployer)
    : IPackageInstaller
{
    private static readonly string[] SupportedExtensions = [".msix", ".appx", ".msixbundle", ".appxbundle"];

    public async Task<InstallOutcome> InstallAsync(
        string mainPackagePath,
        IReadOnlyList<string> dependencyPaths,
        IProgress<int> progress,
        PackageInstallOptions options,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(mainPackagePath))
            throw new ArgumentException("Package path is required.", nameof(mainPackagePath));

        if (!File.Exists(mainPackagePath))
            throw new FileNotFoundException("Package file not found.", mainPackagePath);

        var (forceAppShutdown, deferRegistration) = ToDeploymentFlags(options.Policy);

        var dependencyUris = dependencyPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(File.Exists)
            .Where(IsPackageFile)
            .Select(p => new Uri(Path.GetFullPath(p)))
            .ToList();

        progress.Report(0);

        var packageManager = new PackageManager();
        DeploymentResult result;

        if (options.InstallDependenciesSeparately)
        {
            result = await InstallWithSeparateDependenciesAsync(
                packageManager,
                mainPackagePath,
                dependencyUris,
                progress,
                options.ForceUpdateFromAnyVersion,
                deferRegistration,
                forceAppShutdown,
                cancellationToken
            ).ConfigureAwait(false);
        }
        else
        {
            // Windows already resolves an installed framework. Naming it again makes the whole request
            // fail with 0x80073D02 when any unpackaged app (Raven itself, unless self-contained) holds a
            // dynamic dependency on it; deferring the registration does not get past that.
            var missingDependencyUris = dependencyUris
                .Where(uri => !deployer.IsInstalled(packageManager, uri.LocalPath))
                .ToList();

            var addPackageOptions = PackageDeployer.BuildAddPackageOptions(
                forceAppShutdown,
                options.ForceUpdateFromAnyVersion,
                deferRegistration,
                missingDependencyUris
            );

            try
            {
                result = await AddPackageAsync(packageManager, mainPackagePath, progress, addPackageOptions, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (PackageDeploymentException pde)
            {
                logger.LogError(
                    pde,
                    "Package install failed | Path={PackagePath} | Dependencies={Dependencies} | Error={Error} | HRESULT=0x{HResult:X8} | Extended=0x{ExtendedHResult:X8}",
                    mainPackagePath,
                    FileNames(missingDependencyUris),
                    pde.Message,
                    pde.OuterHResult,
                    pde.ExtendedHResult ?? 0
                );
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Package install failed | Path={PackagePath} | Dependencies={Dependencies} | IgnoreVersion={IgnoreVersion}",
                    mainPackagePath,
                    FileNames(missingDependencyUris),
                    options.ForceUpdateFromAnyVersion
                );
                throw;
            }
        }

        progress.Report(100);
        return ToOutcome(result.IsRegistered);
    }

    public async Task<Version?> GetInstalledVersionAsync(string? packageFamilyName, CancellationToken cancellationToken) =>
        (await installed.FindAsync(packageFamilyName, cancellationToken).ConfigureAwait(false))?.Version;

    internal static (bool ForceAppShutdown, bool DeferRegistration) ToDeploymentFlags(InstallPolicy policy) =>
        policy switch
        {
            InstallPolicy.DeferIfInUse => (ForceAppShutdown: false, DeferRegistration: true),
            _ => (ForceAppShutdown: true, DeferRegistration: false),
        };

    /// <summary>
    /// Map the deployment engine's reported state. The job runner also reconciles pending registration.
    /// </summary>
    internal static InstallOutcome ToOutcome(bool isRegistered) =>
        !isRegistered ? InstallOutcome.RegistrationDeferred : InstallOutcome.Registered;

    private static string FileNames(IEnumerable<Uri> packages) =>
        string.Join(", ", packages.Select(uri => Path.GetFileName(uri.LocalPath)));

    private static bool IsPackageFile(string path)
    {
        var ext = Path.GetExtension(path);
        return SupportedExtensions.Any(e => ext.Equals(e, StringComparison.OrdinalIgnoreCase));
    }

    private static Task<DeploymentResult> AddPackageAsync(
        PackageManager packageManager,
        string packagePath,
        IProgress<int> progress,
        AddPackageOptions addPackageOptions,
        CancellationToken cancellationToken
    )
    {
        // Dependencies may have completed since the runner's pre-install cancellation check.
        cancellationToken.ThrowIfCancellationRequested();
        return PackageDeployer.RunAsync(
            packageManager.AddPackageByUriAsync(new Uri(Path.GetFullPath(packagePath)), addPackageOptions),
            progress.Report,
            cancellationToken
        );
    }

    /// <summary>
    /// Installs each dependency as its own standalone package (best-effort), then installs the main
    /// package without forcing its dependency array. Used in bypass mode where the dependency set may
    /// contain extra architectures or superseded framework versions: those install (or fail) on their
    /// own and the ones that don't apply are simply skipped, instead of failing the whole main install
    /// — which is what happens when an incompatible package is passed as one of the main's required
    /// dependencies.
    /// </summary>
    private async Task<DeploymentResult> InstallWithSeparateDependenciesAsync(
        PackageManager packageManager,
        string packagePath,
        IReadOnlyList<Uri> dependencyUris,
        IProgress<int> progress,
        bool forceUpdateFromAnyVersion,
        bool deferRegistration,
        bool forceAppShutdown,
        CancellationToken cancellationToken
    )
    {
        // Reserve the last slice of the bar for the main package.
        await deployer.InstallDependenciesAsync(
            packageManager,
            dependencyUris,
            forceAppShutdown,
            forceUpdateFromAnyVersion,
            deferRegistration,
            skipInstalled: false,
            onInstalled: (done, total) => progress.Report((int)(done / (double)(total + 1) * 100)),
            cancellationToken
        ).ConfigureAwait(false);

        // Install the main last with no forced dependency array: the frameworks it needs have just
        // been registered above, so the deployment engine resolves them from the installed set.
        var mainOptions = PackageDeployer.BuildAddPackageOptions(
            forceAppShutdown,
            forceUpdateFromAnyVersion,
            deferRegistration
        );

        try
        {
            return await AddPackageAsync(packageManager, packagePath, progress, mainOptions, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (PackageDeploymentException pde)
        {
            logger.LogError(
                pde,
                "Package install failed (bypass / separate dependencies) | Path={PackagePath} | Dependencies={Dependencies} | Error={Error} | HRESULT=0x{HResult:X8} | Extended=0x{ExtendedHResult:X8}",
                packagePath,
                FileNames(dependencyUris),
                pde.Message,
                pde.OuterHResult,
                pde.ExtendedHResult ?? 0
            );
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Package install failed (bypass / separate dependencies) | Path={PackagePath} | Dependencies={Dependencies}",
                packagePath,
                FileNames(dependencyUris)
            );
            throw;
        }
    }
}
