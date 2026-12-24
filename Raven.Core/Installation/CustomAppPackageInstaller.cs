using Microsoft.Extensions.Logging;
using Raven.Core.Packages;
using Raven.Core.Platform;

namespace Raven.Core.Installation;

/// <param name="ArchRid">The architecture to take from a bundle.</param>
/// <param name="SkipRegistration">Leave the app unregistered: only its files are placed (and shortcuts made).</param>
public sealed record LooseInstallRequest(
    string PackagePath,
    string TargetParentFolder,
    string ArchRid,
    bool RemoveSignature = false,
    bool SkipRegistration = false,
    bool CreateStartMenuShortcut = false,
    bool CreateDesktopShortcut = false,
    IReadOnlyList<string>? DependencyPaths = null
);

/// <summary>
/// Loose-file ("developer mode") installer. Extracts a package/bundle, moves the loose files to a
/// folder named after the app under the user's chosen folder, optionally strips the signature, and
/// either registers from the loose AppxManifest.xml or leaves the package unregistered and creates
/// shortcuts. The pieces: <see cref="PackageExtractor"/>, <see cref="LooseAppRegistrar"/> and
/// <see cref="ShortcutService"/>.
/// </summary>
public sealed class CustomAppPackageInstaller(
    PackageExtractor extractor,
    LooseAppRegistrar registrar,
    ShortcutService shortcuts,
    RavenPaths paths,
    ILogger<CustomAppPackageInstaller> logger)
{
    /// <param name="progress">Install progress, 0–100.</param>
    /// <exception cref="CustomInstallException">The package can't be installed for a reason the user can act on.</exception>
    /// <exception cref="PackageDeploymentException">Windows refused the registration.</exception>
    public async Task InstallAsync(LooseInstallRequest request, IProgress<int> progress, CancellationToken cancellationToken)
    {
        var (packagePath, targetParentFolder, archRid) = (request.PackagePath, request.TargetParentFolder, request.ArchRid);
        if (string.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath))
            throw new FileNotFoundException("Package file not found.", packagePath);
        if (string.IsNullOrWhiteSpace(targetParentFolder) || !Directory.Exists(targetParentFolder))
            throw new DirectoryNotFoundException($"Install folder not found: {targetParentFolder}");

        var workRoot = Path.Combine(paths.CustomInstallWorkDirectory, Guid.NewGuid().ToString("N"));

        string? target = null;
        string? staging = null;
        var targetOwned = false;
        var stagingOwned = false;
        var emptyTargetRemoved = false;
        var preserveEmptyTarget = false;
        var registrationStarted = false;
        try
        {
            progress.Report(0);
            var looseDir = await extractor.ExtractAsync(packagePath, workRoot, archRid, cancellationToken).ConfigureAwait(false);
            progress.Report(45);

            var appManifestPath = Path.Combine(looseDir, "AppxManifest.xml");
            if (!File.Exists(appManifestPath))
                throw new CustomInstallException(CustomInstallError.ManifestMissing, "AppxManifest.xml not found in package.");

            var appName = LoosePackageInspector.ExtractAppName(
                await File.ReadAllTextAsync(appManifestPath, cancellationToken).ConfigureAwait(false));
            var folderName = LoosePackageInspector.SanitizeFolderName(appName);
            target = Path.Combine(targetParentFolder, folderName);

            // Validate the unregistered executable before any user-selected location is changed.
            if (request.SkipRegistration && string.IsNullOrEmpty(LooseAppRegistrar.FindExecutable(looseDir,
                await File.ReadAllTextAsync(appManifestPath, cancellationToken).ConfigureAwait(false))))
                throw new CustomInstallException(CustomInstallError.ExecutableNotFound,
                    "Unable to find executable. This app might not be able to run unregistered.");

            if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
                throw new CustomInstallException(
                    CustomInstallError.FolderExists, $"Target folder already exists: {target}", folderName);

            preserveEmptyTarget = Directory.Exists(target);
            // Stage on the destination volume first. A partial cross-volume copy never owns
            // the final folder, and a rename only succeeds if no other installer placed it.
            staging = Path.Combine(targetParentFolder, ".raven-install-" + Guid.NewGuid().ToString("N"));
            PlaceStaging(looseDir, staging, cancellationToken);
            stagingOwned = true;
            cancellationToken.ThrowIfCancellationRequested();
            if (preserveEmptyTarget)
            {
                Directory.Delete(target);
                emptyTargetRemoved = true;
            }
            Directory.Move(staging, target);
            targetOwned = true;
            progress.Report(65);

            if (request.RemoveSignature)
                RemoveSignatureFile(target);

            progress.Report(66);
            await registrar.InstallDependenciesAsync(request.DependencyPaths, cancellationToken).ConfigureAwait(false);

            if (request.SkipRegistration)
            {
                var exePath = LooseAppRegistrar.FindExecutable(
                    target,
                    await File.ReadAllTextAsync(Path.Combine(target, "AppxManifest.xml"), cancellationToken).ConfigureAwait(false));
                if (string.IsNullOrEmpty(exePath))
                {
                    logger.LogWarning("Custom install: executable not found in {Folder}; unregistered app may fail to run.", target);
                    throw new CustomInstallException(
                        CustomInstallError.ExecutableNotFound,
                        "Unable to find executable. This app might not be able to run unregistered.");
                }

                if (request.CreateStartMenuShortcut || request.CreateDesktopShortcut)
                {
                    progress.Report(85);
                    shortcuts.Create(appName, exePath, request.CreateStartMenuShortcut, request.CreateDesktopShortcut);
                }

                logger.LogInformation(
                    "Custom install completed without package registration | Folder={Folder} | StartMenuShortcut={StartMenu} | DesktopShortcut={Desktop}",
                    target, request.CreateStartMenuShortcut, request.CreateDesktopShortcut);
            }
            else
            {
                cancellationToken.ThrowIfCancellationRequested();
                registrationStarted = true;
                await registrar.RegisterAppAsync(
                    target,
                    percent => { if (!cancellationToken.IsCancellationRequested) progress.Report(70 + (int)(percent * 0.30)); },
                    cancellationToken).ConfigureAwait(false);
            }

            progress.Report(100);
        }
        catch (Exception ex)
        {
            // After submission Windows may retain registration even when awaiting it failed.
            // Only delete files this attempt placed before that ownership boundary.
            if (targetOwned && !registrationStarted && target is not null)
            {
                try
                {
                    Directory.Delete(target, recursive: true);
                    if (preserveEmptyTarget) Directory.CreateDirectory(target);
                }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(cleanupError, "Custom install: could not clean failed placement at {Folder}", target);
                }
            }
            else if (!targetOwned && emptyTargetRemoved && target is not null && !Directory.Exists(target))
            {
                try { Directory.CreateDirectory(target); }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(cleanupError, "Custom install: could not restore empty folder at {Folder}", target);
                }
            }
            logger.LogError(
                ex,
                "Custom install failed | Path={Path} | Folder={Folder} | RemoveSig={RemoveSig} | SkipRegistration={SkipRegistration}",
                packagePath, targetParentFolder, request.RemoveSignature, request.SkipRegistration);
            throw;
        }
        finally
        {
            try
            {
                if (stagingOwned && staging is not null && Directory.Exists(staging))
                    Directory.Delete(staging, recursive: true);
                if (Directory.Exists(workRoot))
                    Directory.Delete(workRoot, recursive: true);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Custom install: temp cleanup failed (ignored)");
            }
        }
    }

    private void RemoveSignatureFile(string appFolder)
    {
        try
        {
            var signature = Path.Combine(appFolder, "AppxSignature.p7x");
            if (File.Exists(signature))
                File.Delete(signature);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Custom install: signature removal failed (ignored)");
        }
    }

    internal static void PlaceStaging(string source, string destination, CancellationToken cancellationToken,
        bool copyAcrossVolumes = false)
    {
        if (!copyAcrossVolumes)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (IOException error) when ((error.HResult & 0xffff) == 17)
            {
                // ERROR_NOT_SAME_DEVICE, including mounted volumes under the same drive root.
            }
        }

        // Caller chooses a new attempt-specific location, never an existing user directory.
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("The staging folder already exists.");
        Directory.CreateDirectory(destination);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
            }
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destFile = Path.Combine(destination, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
                File.Copy(file, destFile, overwrite: false);
            }
        }
        catch
        {
            try { Directory.Delete(destination, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
