using Microsoft.Extensions.Logging;
using Raven.Core.Catalog;
using Raven.Core.Packages;
using Raven.Core.Platform;
using Raven.Core.Settings;
using Raven.Core.Updates;
using StoreListings.Library;

namespace Raven.Core.Downloads;

/// <summary>
/// Specific reason a download URL could not be resolved for a product, so the UI
/// can show an actionable message instead of a generic "not supported" error and
/// the logs record exactly which stage failed.
/// </summary>
public enum DownloadUrlFailureReason
{
    /// <summary>Querying the Store catalog / update service failed (often transient or network related).</summary>
    StoreQueryFailed,

    /// <summary>The app requires a newer Windows version than this device is running.</summary>
    OsVersionIncompatible,

    /// <summary>No build matches this device's CPU architecture.</summary>
    ArchitectureIncompatible,

    /// <summary>No installable package/installer is published for this app.</summary>
    NoInstallerAvailable,

    /// <summary>A download link for the package or one of its dependencies could not be retrieved.</summary>
    DownloadInfoUnavailable,

    /// <summary>The product uses an installer type Raven does not support.</summary>
    UnsupportedInstallerType,
}

/// <summary>
/// Resolves the download URLs (main package plus framework dependencies, or the unpackaged
/// installer) for a Store product via FE3/DCAT.
/// </summary>
public sealed class DownloadUrlResolver : IDownloadUrlResolver
{
    private readonly Fe3CatalogClient _fe3;
    private readonly IArchitectureSelectorService _architecture;
    private readonly ILogger<DownloadUrlResolver> _logger;
    private readonly DcatPrefetchCache _prefetch;

    public DownloadUrlResolver(
        Fe3CatalogClient fe3,
        IArchitectureSelectorService architecture,
        ILogger<DownloadUrlResolver> logger,
        DcatPrefetchCache prefetch
    )
    {
        _fe3 = fe3;
        _architecture = architecture;
        _logger = logger;
        _prefetch = prefetch;
    }

    private static bool IsLikelyResourceOnlyPackage(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        var n = fileName;
        return n.Contains("language-", StringComparison.OrdinalIgnoreCase)
            || n.Contains("_language", StringComparison.OrdinalIgnoreCase)
            || n.Contains("scale-", StringComparison.OrdinalIgnoreCase)
            || n.Contains("_scale", StringComparison.OrdinalIgnoreCase)
            || n.Contains("localization", StringComparison.OrdinalIgnoreCase)
            || n.Contains(".resources", StringComparison.OrdinalIgnoreCase)
            || n.Contains("resources", StringComparison.OrdinalIgnoreCase)
            || n.Contains("resource", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Collapses a framework's versioned PackageIdentityName to a stable "family" key by removing
    /// dotted numeric segments, so different releases of the same framework
    /// (e.g. Microsoft.WindowsAppRuntime.1.4 / .1.5 / .1.7 -> microsoft.windowsappruntime) group
    /// together and only the latest is selected. VCLibs (one version) stays its own family.
    /// </summary>
    private static string GetFrameworkFamilyKey(string? packageIdentityName)
    {
        if (string.IsNullOrWhiteSpace(packageIdentityName))
            return string.Empty;

        var segments = packageIdentityName
            .Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => !s.All(char.IsDigit));

        return string.Join('.', segments).ToLowerInvariant();
    }

    /// <summary>
    /// Picks the framework dependency file(s) for a single framework family (every architecture and
    /// version variant grouped under one family key), honouring the architecture priority for the
    /// chosen main.
    /// <para>
    /// Architectures outside the priority list are never returned — an x64 install must not receive
    /// arm64 packages, regardless of mode.
    /// </para>
    /// <para>
    /// Normal mode returns a single file: the highest-priority architecture that exists (x64, then
    /// x86, then neutral for an x64 system), at its latest version. Bypass mode
    /// (<paramref name="includeAllSupportedArchs"/>) returns <i>every</i> supported-architecture
    /// build of <i>every</i> version FE3 returned (older releases included), so the installer can try
    /// them all.
    /// </para>
    /// </summary>
    private static IEnumerable<FE3Handler.SyncUpdatesResponse.Update> SelectFrameworkDependencies(
        IReadOnlyList<FE3Handler.SyncUpdatesResponse.Update> frameworkGroup,
        string archRid,
        bool includeAllSupportedArchs
    )
    {
        if (frameworkGroup.Count == 0)
            return Array.Empty<FE3Handler.SyncUpdatesResponse.Update>();

        // Prefer non-resource packages.
        var nonResource = frameworkGroup
            .Where(u => !IsLikelyResourceOnlyPackage(u.FileName))
            .ToList();

        var candidates = nonResource.Count > 0 ? nonResource : frameworkGroup.ToList();
        var priorities = ArchSelection.GetArchPriorities(archRid, isPackaged: true);

        if (includeAllSupportedArchs)
        {
            // Bypass mode: keep every supported-architecture build of every version. Architectures
            return candidates
                .Where(u =>
                    priorities.Contains(
                        ArchSelection.ParseArchString(
                            u.FileName ?? u.PackageIdentityName,
                            isPackaged: true
                        )
                    )
                )
                .ToList();
        }

        // Normal mode: a single file — the highest-priority architecture that exists, latest version.
        foreach (var pref in priorities)
        {
            var matches = candidates
                .Where(u =>
                    ArchSelection.ParseArchString(
                        u.FileName ?? u.PackageIdentityName,
                        isPackaged: true
                    ) == pref
                )
                .ToList();

            if (matches.Count == 0)
                continue;

            // Latest version of this architecture; shortest filename to avoid edge-case variants.
            return new[]
            {
                matches
                    .OrderByDescending(u => u.Version)
                    .ThenBy(u => (u.FileName ?? string.Empty).Length)
                    .First(),
            };
        }

        // No architecturally-compatible build for the chosen main; contribute no dependency
        return Array.Empty<FE3Handler.SyncUpdatesResponse.Update>();
    }

    public async Task<DownloadUrlResolution> ResolveAsync(
        string productId,
        InstallerType installerType,
        Market market,
        Lang language,
        bool ignoreDependencyFilter = false,
        string? archRid = null,
        CancellationToken cancellationToken = default
    )
    {
        var OSVersion = SystemInfo.GetExactWindowsVersion();
        archRid ??= _architecture.SelectedArchRid;

        DownloadUrlResolution Fail(DownloadUrlFailureReason reason)
        {
            _logger.LogWarning(
                "Download URL resolution failed | Reason={Reason} | ProductId={ProductId} | InstallerType={InstallerType} | OSVersion={OSVersion} | Arch={Arch}",
                reason,
                productId,
                installerType,
                OSVersion,
                archRid
            );
            return DownloadUrlResolution.Fail(reason);
        }

        switch (installerType)
        {
            case InstallerType.Packaged:
                {
                    var context = await _fe3.GetPackagedSelectionContextAsync(
                        productId,
                        // Reuse the catalog response fetched when the product page opened
                        // (same product/market/language within 5 min) instead of re-downloading it.
                        new Fe3QueryOptions(
                            market,
                            language,
                            archRid,
                            _prefetch.TryGet(productId, market, language)
                        ),
                        cancellationToken
                    ).ConfigureAwait(false);

                    if (context.Value is not { } selectionContext)
                    {
                        return Fail(context.Failure);
                    }

                    // Helper func to fetch the download URL + blockmap for one update and package it into a FileEntry
                    async Task<FileEntry?> ResolveDownloadEntry(
                        FE3Handler.SyncUpdatesResponse.Update update,
                        IReadOnlyList<FileEntry> dependencies
                    )
                    {
                        var info = await FE3Handler.GetPackageDownloadInfo(
                            selectionContext.NewCookie,
                            update.UpdateID,
                            update.RevisionNumber,
                            update.Digest,
                            language,
                            market,
                            Fe3Defaults.CurrentBranch,
                            Fe3Defaults.FlightRing,
                            Fe3Defaults.FlightingBranchName,
                            selectionContext.OsVersion,
                            Fe3Defaults.DeviceFamily,
                            cancellationToken,
                            selectionContext.OsArch
                        ).ConfigureAwait(false);

                        if (!info.IsSuccess)
                            return null;

                        return new FileEntry(
                            FileName: update.FileName,
                            Url: info.Value.Package.Url,
                            Dependencies: dependencies,
                            Digest: info.Value.Package.Digest,
                            BlockmapUrl: info.Value.BlockmapCab?.Url,
                            BlockmapCabFileDigest: info.Value.BlockmapCab?.Digest
                        );
                    }

                    var orderedCandidates = ArchSelection.OrderCandidatesByVersionAndArch(
                        selectionContext.Candidates,
                        c => c.FileName ?? c.PackageIdentityName,
                        c => c.Version,
                        selectionContext.ArchRid,
                        isPackaged: true
                    ).ToList();

                    if (orderedCandidates.Count == 0)
                    {
                        return Fail(DownloadUrlFailureReason.ArchitectureIncompatible);
                    }

                    foreach (var main in orderedCandidates)
                    {
                        var arch = ArchSelection.ParseArchString(main.FileName ?? main.PackageIdentityName, isPackaged: true);
                        var depArch = arch == "neutral" ? selectionContext.ArchRid : arch;

                        // Walk the FE3 bundle tree for this build's framework leaves (every
                        // architecture variant Microsoft bundled with it).
                        var bundledDeps = selectionContext.SyncResponse.ResolveDependencies(main);

                        if (bundledDeps.Count == 0)
                        {
                            _logger.LogWarning(
                                "FE3 bundle tree returned no dependencies | ProductId={ProductId} | Main={FileName} | Version={Version}",
                                productId,
                                main.FileName,
                                main.Version
                            );
                        }

                        // Narrow to the main's architecture (normal) or every supported
                        // architecture (bypass), one framework family at a time.
                        var requiredDepUpdates = bundledDeps
                            .GroupBy(d => GetFrameworkFamilyKey(d.PackageIdentityName))
                            .SelectMany(group =>
                                SelectFrameworkDependencies(
                                    group.ToList(),
                                    depArch,
                                    includeAllSupportedArchs: ignoreDependencyFilter
                                )
                            )
                            .Distinct()
                            .ToList();

                        // Get url for all dependencies of this build. Each ResolveDownloadEntry
                        // is an independent FE3 POST (no shared mutable state), so run them
                        // concurrently — saves one round trip per dependency beyond the first.
                        var depResults = await Task.WhenAll(
                            requiredDepUpdates.Select(depUpdate =>
                                ResolveDownloadEntry(depUpdate, Array.Empty<FileEntry>())
                            )
                        ).ConfigureAwait(false);

                        if (depResults.Any(r => r is null))
                            continue; // A dependency URL failed; try the next candidate.

                        var depEntries = depResults.Select(r => r!).ToList();

                        // Get url for the main file.
                        var mainEntry = await ResolveDownloadEntry(main, depEntries).ConfigureAwait(false);

                        if (mainEntry is null)
                            continue; // Main URL failed; try the next candidate.

                        return new DownloadUrlResolution(mainEntry);
                    }

                    return Fail(DownloadUrlFailureReason.DownloadInfoUnavailable);
                }
            case InstallerType.Unpackaged:
                {
                    var context = await _fe3.GetUnpackagedSelectionContextAsync(
                        productId,
                        new Fe3QueryOptions(market, language, archRid),
                        cancellationToken
                    ).ConfigureAwait(false);

                    if (context.Value is not { } selectionContext)
                    {
                        return Fail(context.Failure);
                    }

                    return new DownloadUrlResolution(new FileEntry(
                        FileName: selectionContext.FileName,
                        Url: selectionContext.InstallerUrl,
                        Dependencies: Array.Empty<FileEntry>(),
                        Sha256: selectionContext.InstallerSha256
                    ));
                }

            default:
                return Fail(DownloadUrlFailureReason.UnsupportedInstallerType);
        }
    }
}
