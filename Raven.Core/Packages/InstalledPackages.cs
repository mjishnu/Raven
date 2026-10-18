using Windows.ApplicationModel;
using Windows.Management.Deployment;
using Windows.System;

namespace Raven.Core.Packages;

/// <summary>An installed packaged app: its main package.</summary>
/// <param name="ArchRid"><c>x64</c>, <c>x86</c> or <c>arm64</c>; null for an architecture-neutral package.</param>
public sealed record InstalledPackage(string PackageFamilyName, string DisplayName, Version Version, string? ArchRid);

/// <summary>The packaged apps installed for the current user. Queries run off the calling thread.</summary>
public interface IInstalledPackages
{
    /// <summary>Store-signed apps (no frameworks or resource packages), one per family: its highest version.</summary>
    Task<IReadOnlyList<InstalledPackage>> GetStoreAppsAsync(CancellationToken cancellationToken = default);

    /// <summary>The installed main package of the family, or null.</summary>
    Task<InstalledPackage?> FindAsync(string? packageFamilyName, CancellationToken cancellationToken = default);
}

/// <summary>Reads installed packages through <see cref="PackageManager"/>.</summary>
public sealed class InstalledPackages : IInstalledPackages
{
    public Task<IReadOnlyList<InstalledPackage>> GetStoreAppsAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => LatestPerFamily(QueryStoreApps()), cancellationToken);

    public Task<InstalledPackage?> FindAsync(string? packageFamilyName, CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(packageFamilyName)
            ? Task.FromResult<InstalledPackage?>(null)
            : Task.Run(() => Find(packageFamilyName), cancellationToken);

    /// <summary>A blocking lookup, for the app's remaining synchronous callers (<see cref="PackagedAppDiscovery"/>).</summary>
    internal static InstalledPackage? Find(string packageFamilyName)
    {
        try
        {
            var packages = new PackageManager().FindPackagesForUser(string.Empty, packageFamilyName).ToList();

            // A family's resource packages (and its bundle) share its name; the main package carries
            // the app's version and architecture.
            var main = packages.Where(p => !p.IsResourcePackage && !p.IsBundle && !p.IsFramework).ToList();
            return (main.Count > 0 ? main : packages)
                .Select(p => ToInstalledPackage(p, packageFamilyName))
                .MaxBy(p => p.Version);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>The highest version of each family; family names compare case-insensitively.</summary>
    internal static IReadOnlyList<InstalledPackage> LatestPerFamily(IEnumerable<InstalledPackage> packages) =>
        packages
            .GroupBy(p => p.PackageFamilyName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.MaxBy(p => p.Version)!)
            .ToList();

    internal static string? ToArchRid(ProcessorArchitecture architecture) =>
        architecture switch
        {
            ProcessorArchitecture.X64 => "x64",
            ProcessorArchitecture.X86 or ProcessorArchitecture.X86OnArm64 => "x86",
            ProcessorArchitecture.Arm64 => "arm64",
            _ => null,
        };

    private static List<InstalledPackage> QueryStoreApps()
    {
        IEnumerable<Package> packages;
        try
        {
            packages = new PackageManager().FindPackagesForUser(string.Empty);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return [];
        }

        var results = new List<InstalledPackage>();
        foreach (var package in packages)
        {
            try
            {
                if (package.IsFramework || package.IsResourcePackage || package.SignatureKind != PackageSignatureKind.Store)
                    continue;

                var pfn = package.Id?.FamilyName;
                if (string.IsNullOrWhiteSpace(pfn))
                    continue;

                results.Add(ToInstalledPackage(package, pfn));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A package whose metadata can't be read is skipped.
            }
        }

        return results;
    }

    private static InstalledPackage ToInstalledPackage(Package package, string packageFamilyName)
    {
        var id = package.Id;
        var v = id.Version;

        string displayName;
        try
        {
            displayName = package.DisplayName;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            displayName = id.Name ?? packageFamilyName;
        }

        return new InstalledPackage(
            id.FamilyName ?? packageFamilyName,
            displayName,
            new Version(v.Major, v.Minor, v.Build, v.Revision),
            ToArchRid(id.Architecture)
        );
    }
}
