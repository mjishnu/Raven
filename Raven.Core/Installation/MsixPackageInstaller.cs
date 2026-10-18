using Microsoft.Extensions.Logging;
using Raven.Core.Packages;
using Windows.Management.Deployment;

namespace Raven.Core.Installation;

/// <summary>
/// Installs MSIX/AppX packages for the current user through <see cref="PackageManager"/>. Whether
/// running apps are closed or the registration is deferred comes only from the request's
/// <see cref="InstallPolicy"/>.
/// </summary>
public sealed class MsixPackageInstaller(ILogger<MsixPackageInstaller> logger, IInstalledPackages installed) : IPackageInstaller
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
            var addPackageOptions = BuildAddPackageOptions(
                forceAppShutdown,
                options.ForceUpdateFromAnyVersion,
                deferRegistration,
                dependencyUris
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
                    "Package install failed | Path={PackagePath} | Dependencies={DependencyCount} | Error={Error} | HRESULT=0x{HResult:X8} | Extended=0x{ExtendedHResult:X8}",
                    mainPackagePath,
                    dependencyUris.Count,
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
                    "Package install failed | Path={PackagePath} | Dependencies={DependencyCount} | IgnoreVersion={IgnoreVersion}",
                    mainPackagePath,
                    dependencyUris.Count,
                    options.ForceUpdateFromAnyVersion
                );
                throw;
            }
        }

        progress.Report(100);
        return ToOutcome(result.IsRegistered, deferRegistration);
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
    /// A successful deployment that asked to defer registration and wasn't registered is staged until
    /// the app next starts. Without deferral a successful deployment is always registered.
    /// </summary>
    internal static InstallOutcome ToOutcome(bool isRegistered, bool deferRegistration) =>
        deferRegistration && !isRegistered ? InstallOutcome.RegistrationDeferred : InstallOutcome.Registered;

    private static bool IsPackageFile(string path)
    {
        var ext = Path.GetExtension(path);
        return SupportedExtensions.Any(e => ext.Equals(e, StringComparison.OrdinalIgnoreCase));
    }

    private static AddPackageOptions BuildAddPackageOptions(
        bool forceAppShutdown,
        bool forceUpdateFromAnyVersion,
        bool deferRegistration,
        IEnumerable<Uri>? dependencyPackageUris = null
    )
    {
        var options = new AddPackageOptions
        {
            ForceAppShutdown = forceAppShutdown,
            ForceUpdateFromAnyVersion = forceUpdateFromAnyVersion,
            DeferRegistrationWhenPackagesAreInUse = deferRegistration,
        };

        if (dependencyPackageUris != null)
        {
            foreach (var dep in dependencyPackageUris)
            {
                options.DependencyPackageUris.Add(dep);
            }
        }

        return options;
    }

    private static async Task<DeploymentResult> AddPackageAsync(
        PackageManager packageManager,
        string packagePath,
        IProgress<int> progress,
        AddPackageOptions addPackageOptions,
        CancellationToken cancellationToken
    )
    {
        var packageUri = new Uri(Path.GetFullPath(packagePath));

        var deploymentOperation = packageManager.AddPackageByUriAsync(packageUri, addPackageOptions);

        deploymentOperation.Progress = (_, p) =>
        {
            if (cancellationToken.IsCancellationRequested)
                return;

            progress.Report((int)Math.Clamp(p.percentage, 0, 100));
        };

        try
        {
            var result = await deploymentOperation.AsTask(cancellationToken).ConfigureAwait(false);

            if (result.ErrorText is { Length: > 0 })
                throw new InvalidOperationException(result.ErrorText);

            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // When the deployment engine fails, the raw COMException only carries an
            // HRESULT (e.g. 0x80073CF9). The actual diagnostic detail — such as missing
            // framework dependencies, disk errors, or signature issues — lives in the
            // DeploymentResult attached to the async operation. Extract it so callers
            // (and logs) see the real reason for the failure.
            string? deploymentErrorText = null;
            int? extendedHResult = null;

            try
            {
                var result = deploymentOperation.GetResults();
                if (result?.ErrorText is { Length: > 0 })
                    deploymentErrorText = result.ErrorText;
                if (result?.ExtendedErrorCode != null)
                    extendedHResult = result.ExtendedErrorCode.HResult;
            }
            catch
            {
                // Best-effort; if we can't read the result, fall through with the original exception.
            }

            if (!string.IsNullOrWhiteSpace(deploymentErrorText))
                throw new PackageDeploymentException(ex.HResult, extendedHResult, deploymentErrorText, ex);

            throw;
        }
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
        // Install dependencies first, each as an independent package. Per-package failures are logged
        // and skipped so an incompatible-arch or older variant never aborts the run.
        for (var i = 0; i < dependencyUris.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var depUri = dependencyUris[i];

            // Offer the other selected packages as available dependencies so a framework that depends
            // on another selected framework still resolves regardless of install order.
            var siblings = dependencyUris.Where((_, idx) => idx != i).ToList();

            var depOptions = BuildAddPackageOptions(
                forceAppShutdown,
                forceUpdateFromAnyVersion,
                deferRegistration,
                siblings
            );

            try
            {
                var depResult = await packageManager
                    .AddPackageByUriAsync(depUri, depOptions)
                    .AsTask(cancellationToken)
                    .ConfigureAwait(false);

                if (depResult.ErrorText is { Length: > 0 })
                    logger.LogWarning(
                        "Bypass install: dependency add reported an error for {Dep}: {Error}",
                        depUri.LocalPath,
                        depResult.ErrorText
                    );
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Bypass install: dependency add failed or skipped for {Dep}",
                    depUri.LocalPath
                );
            }

            // Reserve the last slice of the bar for the main package.
            progress.Report((int)((i + 1) / (double)(dependencyUris.Count + 1) * 100));
        }

        // Install the main last with no forced dependency array: the frameworks it needs have just
        // been registered above, so the deployment engine resolves them from the installed set.
        var mainOptions = BuildAddPackageOptions(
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
                "Package install failed (bypass / separate dependencies) | Path={PackagePath} | Dependencies={DependencyCount} | Error={Error} | HRESULT=0x{HResult:X8} | Extended=0x{ExtendedHResult:X8}",
                packagePath,
                dependencyUris.Count,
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
                "Package install failed (bypass / separate dependencies) | Path={PackagePath} | Dependencies={DependencyCount}",
                packagePath,
                dependencyUris.Count
            );
            throw;
        }
    }
}
