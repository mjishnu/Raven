using System.IO.Compression;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Windows.Foundation;
using Windows.Management.Deployment;

namespace Raven.Core.Installation;

/// <summary>
/// The deployment steps both installers share: running a <see cref="PackageManager"/> operation with
/// percent progress and a typed error, and installing a set of dependency packages best-effort.
/// </summary>
public sealed class PackageDeployer(ILogger<PackageDeployer> logger)
{
    /// <summary>Awaits a deployment operation. A failure carries the deployment engine's own error text.</summary>
    public static async Task<DeploymentResult> RunAsync(
        IAsyncOperationWithProgress<DeploymentResult, DeploymentProgress> operation,
        Action<int> onPercent,
        CancellationToken cancellationToken
    )
    {
        operation.Progress = (_, p) =>
        {
            if (cancellationToken.IsCancellationRequested)
                return;

            onPercent((int)Math.Clamp(p.percentage, 0, 100));
        };

        try
        {
            var result = await operation.AsTask(cancellationToken).ConfigureAwait(false);

            if (result.ErrorText is { Length: > 0 })
                throw new PackageDeploymentException(
                    result.ExtendedErrorCode?.HResult ?? 0,
                    result.ExtendedErrorCode?.HResult,
                    result.ErrorText);

            return result;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or PackageDeploymentException))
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
                var result = operation.GetResults();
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
    /// Installs each dependency as its own standalone package (best-effort): per-package failures are
    /// logged and skipped, so an incompatible-architecture or older variant never aborts the run. Each
    /// package is offered the others as available dependencies, so a framework that needs another selected
    /// framework resolves whatever the install order.
    /// </summary>
    /// <param name="skipInstalled">Skip a dependency when the same or a newer version is already installed.</param>
    /// <param name="onInstalled">Called after each dependency with the number done and the total.</param>
    public async Task InstallDependenciesAsync(
        PackageManager packageManager,
        IReadOnlyList<Uri> dependencyUris,
        bool forceAppShutdown,
        bool forceUpdateFromAnyVersion,
        bool deferRegistration,
        bool skipInstalled,
        Action<int, int>? onInstalled,
        CancellationToken cancellationToken
    )
    {
        // An installed package is neither added again nor offered to the others: Windows resolves it
        // already, and naming one that an unpackaged app holds in use fails the request (0x80073D02).
        var pending = skipInstalled
            ? dependencyUris.Where(uri => !IsInstalled(packageManager, uri.LocalPath)).ToList()
            : dependencyUris;

        for (var i = 0; i < pending.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var depUri = pending[i];

            var options = BuildAddPackageOptions(
                forceAppShutdown,
                forceUpdateFromAnyVersion,
                deferRegistration,
                pending.Where((_, idx) => idx != i).ToList()
            );

            try
            {
                var result = await packageManager
                    .AddPackageByUriAsync(depUri, options)
                    .AsTask(cancellationToken)
                    .ConfigureAwait(false);

                if (result.ErrorText is { Length: > 0 })
                    logger.LogWarning("Dependency add reported an error for {Dep}: {Error}", depUri.LocalPath, result.ErrorText);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Dependency add failed or skipped for {Dep}", depUri.LocalPath);
            }

            onInstalled?.Invoke(i + 1, pending.Count);
        }
    }

    internal static AddPackageOptions BuildAddPackageOptions(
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

    /// <summary>The same or a newer version of the package file is installed for the current user.</summary>
    public bool IsInstalled(PackageManager packageManager, string depPackagePath)
    {
        try
        {
            string name, publisher, archStr, versionStr;
            using (var zip = ZipFile.OpenRead(depPackagePath))
            {
                var entry = zip.GetEntry("AppxManifest.xml");
                if (entry is null)
                    return false;
                using var stream = entry.Open();
                var doc = XDocument.Load(stream);
                var identity = doc.Descendants().FirstOrDefault(el => el.Name.LocalName == "Identity");
                if (identity is null)
                    return false;
                name = (string?)identity.Attribute("Name") ?? string.Empty;
                publisher = (string?)identity.Attribute("Publisher") ?? string.Empty;
                versionStr = (string?)identity.Attribute("Version") ?? "0.0.0.0";
                archStr = (string?)identity.Attribute("ProcessorArchitecture") ?? string.Empty;
            }

            if (name.Length == 0 || publisher.Length == 0)
                return false;
            if (!Version.TryParse(versionStr, out var requiredVersion))
                return false;

            foreach (var pkg in packageManager.FindPackagesForUser(string.Empty, name, publisher))
            {
                if (archStr.Length > 0
                    && !archStr.Equals("neutral", StringComparison.OrdinalIgnoreCase)
                    && !pkg.Id.Architecture.ToString().Equals(archStr, StringComparison.OrdinalIgnoreCase))
                    continue;

                var v = pkg.Id.Version;
                if (new Version(v.Major, v.Minor, v.Build, v.Revision) >= requiredVersion)
                    return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Dependency-installed check failed for {Dep}", depPackagePath);
            return false;
        }
    }
}
