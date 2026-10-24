using System.IO.Compression;
using Microsoft.Extensions.Logging;
using Raven.Core.Packages;

namespace Raven.Core.Installation;

/// <summary>
/// Unpacks an MSIX/AppX package or bundle into loose files. From a bundle it takes the application
/// package for the architecture and overlays the resource packages (never overwriting its files).
/// </summary>
public sealed class PackageExtractor(ILogger<PackageExtractor> logger)
{
    private static readonly string[] BundleExtensions = [".appxbundle", ".msixbundle"];

    /// <summary>Extracts under <paramref name="workRoot"/> and returns the folder holding the app's loose files.</summary>
    /// <exception cref="CustomInstallException">The bundle has no manifest, no package for the architecture, or a missing inner package.</exception>
    public async Task<string> ExtractAsync(string packagePath, string workRoot, string archRid, CancellationToken cancellationToken)
    {
        var outerDir = Path.Combine(workRoot, "outer");
        Directory.CreateDirectory(outerDir);
        ExtractToDirectory(packagePath, outerDir);

        if (!BundleExtensions.Contains(Path.GetExtension(packagePath).ToLowerInvariant()))
            return outerDir;

        var bundleManifestPath = Path.Combine(outerDir, "AppxMetadata", "AppxBundleManifest.xml");
        if (!File.Exists(bundleManifestPath))
            throw new CustomInstallException(CustomInstallError.ManifestMissing, "AppxBundleManifest.xml not found.");

        var bundleXml = await File.ReadAllTextAsync(bundleManifestPath, cancellationToken).ConfigureAwait(false);
        var selected = LoosePackageInspector.SelectApplicationPackage(
                LoosePackageInspector.ParseBundleApplicationPackages(bundleXml), archRid)
            ?? throw new CustomInstallException(CustomInstallError.NoCompatibleArch, "No compatible architecture in bundle.");

        logger.LogInformation(
            "Custom install: selected bundle package {File} (arch {Arch}) for {Rid}",
            selected.FileName,
            selected.Architecture,
            archRid);

        var innerPackagePath = LoosePackageInspector.ResolveFileReference(outerDir, selected.FileName)
            ?? throw new CustomInstallException(CustomInstallError.Generic, "Inner package reference escapes the bundle.");
        if (!File.Exists(innerPackagePath))
            throw new CustomInstallException(
                CustomInstallError.Generic,
                $"Inner package '{selected.FileName}' was listed in the bundle manifest but is not present in the archive.");

        var innerDir = Path.Combine(workRoot, "inner");
        Directory.CreateDirectory(innerDir);
        ExtractToDirectory(innerPackagePath, innerDir);

        foreach (var resourceFile in LoosePackageInspector.ParseBundleResourcePackageFiles(bundleXml))
        {
            var resourcePackagePath = LoosePackageInspector.ResolveFileReference(outerDir, resourceFile)
                ?? throw new CustomInstallException(CustomInstallError.Generic, "Resource package reference escapes the bundle.");
            if (!File.Exists(resourcePackagePath))
                continue;

            logger.LogInformation("Custom install: overlaying bundle resource package {File}", resourceFile);
            ExtractToDirectory(resourcePackagePath, innerDir, overwrite: false, ignoreFootprint: true);
        }

        return innerDir;
    }

    /// <summary>Unzips a package. Entries that would land outside the folder are skipped.</summary>
    internal static void ExtractToDirectory(string zipPath, string destinationDir, bool overwrite = true, bool ignoreFootprint = false)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var fullDestDir = Path.GetFullPath(destinationDir);
        if (!fullDestDir.EndsWith(Path.DirectorySeparatorChar))
            fullDestDir += Path.DirectorySeparatorChar;

        foreach (var entry in archive.Entries)
        {
            var decodedName = Uri.UnescapeDataString(entry.FullName).Replace('/', Path.DirectorySeparatorChar);
            if (ignoreFootprint && IsFootprintFile(decodedName))
                continue;

            var destPath = Path.GetFullPath(Path.Combine(destinationDir, decodedName));

            if (!destPath.StartsWith(fullDestDir, StringComparison.OrdinalIgnoreCase))
                continue;

            if (entry.Name.Length == 0)
            {
                Directory.CreateDirectory(destPath);
            }
            else
            {
                if (!overwrite && File.Exists(destPath))
                    continue;

                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                entry.ExtractToFile(destPath, overwrite: overwrite);
            }
        }
    }

    private static bool IsFootprintFile(string entryName)
    {
        var fileName = Path.GetFileName(entryName);
        if (fileName.Equals("AppxManifest.xml", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("AppxBlockMap.xml", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("AppxSignature.p7x", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return entryName.StartsWith("AppxMetadata" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
