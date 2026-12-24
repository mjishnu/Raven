using Microsoft.Extensions.Logging;
using Raven.Core.Catalog;
using Raven.Core.Packages;
using Raven.Core.Platform;
using Raven.Core.Settings;
using Raven.Core.Updates;
using StoreListings.Library;
using UnpackagedInstaller = (string InstallerUrl, string FileName, string InstallerSwitches, string Version, string InstallerSha256, string architecture, string locale);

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

    /// <summary>The explicitly chosen build is no longer offered by the Store.</summary>
    SelectedVersionUnavailable,
}

/// <summary>
/// Resolves the download URLs (main package plus framework dependencies, or the unpackaged
/// installer) for a Store product via FE3/DCAT.
/// </summary>
public sealed class DownloadUrlResolver : IDownloadUrlResolver
{
    private const int DownloadInfoAttempts = 5;

    internal Func<FE3Handler.SyncUpdatesResponse.Update, Fe3CatalogClient.PackagedSelectionContext, Market, Lang, CancellationToken, Task<Result<PackageDownloadInfo>>> GetDownloadInfo { get; init; } =
        (update, context, market, language, cancellationToken) =>
        {
            var (flightRing, flightingBranchName) = Fe3Defaults.GetFlight(context.Ring);
            return FE3Handler.GetPackageDownloadInfo(
                update.UpdateID,
                update.RevisionNumber,
                update.Digest,
                language,
                market,
                Fe3Defaults.CurrentBranch,
                flightRing,
                flightingBranchName,
                context.OsVersion,
                Fe3Defaults.DeviceFamily,
                cancellationToken,
                context.OsArch
            );
        };

    private readonly Fe3CatalogClient _fe3;
    private readonly IArchitectureSelectorService _architecture;
    private readonly ILogger<DownloadUrlResolver> _logger;

    public DownloadUrlResolver(
        Fe3CatalogClient fe3,
        IArchitectureSelectorService architecture,
        ILogger<DownloadUrlResolver> logger
    )
    {
        _fe3 = fe3;
        _architecture = architecture;
        _logger = logger;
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
    /// Picks the framework dependency file(s) for a single framework identity (every architecture and
    /// version variant of one PackageIdentityName), honouring the architecture priority for the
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
            // Bypass mode: keep every supported-architecture build of every version.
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

    /// <summary>
    /// Narrows a build's framework leaves to the files to download: the main's architecture
    /// (normal) or every supported architecture (bypass), one framework identity at a time.
    /// Numbered names such as Microsoft.UI.Xaml.2.7 and .2.8 are separate frameworks a package
    /// can require side by side, so the whole identity name is the group key.
    /// </summary>
    internal static IReadOnlyList<FE3Handler.SyncUpdatesResponse.Update> SelectDependencyUpdates(
        IEnumerable<FE3Handler.SyncUpdatesResponse.Update> bundledDeps,
        string archRid,
        bool includeAllSupportedArchs
    ) =>
        bundledDeps
            .GroupBy(d => d.PackageIdentityName, StringComparer.OrdinalIgnoreCase)
            .SelectMany(group =>
                SelectFrameworkDependencies(group.ToList(), archRid, includeAllSupportedArchs)
            )
            .Distinct()
            .ToList();

    public async Task<VersionListResult> GetVersionsAsync(
        string productId,
        InstallerType installerType,
        Market market,
        Lang language,
        string? archRid = null,
        CancellationToken cancellationToken = default
    )
    {
        archRid ??= _architecture.SelectedArchRid;
        switch (installerType)
        {
            case InstallerType.Packaged:
                var packaged = await _fe3.GetPackagedSelectionContextAsync(
                    productId,
                    new Fe3QueryOptions(market, language, archRid),
                    cancellationToken
                ).ConfigureAwait(false);
                return packaged.Value is { } packagedContext
                    ? GetPackagedVersions(packagedContext)
                    : new([], packaged.Failure);

            case InstallerType.Unpackaged:
                var unpackaged = await _fe3.GetUnpackagedSelectionContextAsync(
                    productId,
                    new Fe3QueryOptions(market, language, archRid),
                    cancellationToken
                ).ConfigureAwait(false);
                return unpackaged.Value is { } unpackagedContext
                    ? GetUnpackagedVersions(unpackagedContext)
                    : new([], unpackaged.Failure);

            default:
                return new([], DownloadUrlFailureReason.UnsupportedInstallerType);
        }
    }

    public async Task<DownloadUrlResolution> ResolveAsync(
        string productId,
        InstallerType installerType,
        Market market,
        Lang language,
        bool ignoreDependencyFilter = false,
        string? archRid = null,
        PackageVersionTarget? versionTarget = null,
        bool freshStoreData = false,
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
                    var (resolution, fromCache) = await ResolvePackagedOnceAsync(
                        productId, market, language, archRid, ignoreDependencyFilter, versionTarget, freshStoreData, cancellationToken
                    ).ConfigureAwait(false);
                    // A failure from cached builds may be the cache's, not the Store's: retry once with fresh data.
                    if (fromCache && resolution.Failure is not null && !cancellationToken.IsCancellationRequested)
                    {
                        (resolution, _) = await ResolvePackagedOnceAsync(
                            productId, market, language, archRid, ignoreDependencyFilter, versionTarget, fresh: true, cancellationToken
                        ).ConfigureAwait(false);
                    }
                    return resolution.Failure is { } failure ? Fail(failure) : resolution;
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
                        return Fail(versionTarget is not null && context.Failure == DownloadUrlFailureReason.NoInstallerAvailable
                            ? DownloadUrlFailureReason.SelectedVersionUnavailable : context.Failure);
                    }

                    return ResolveUnpackaged(selectionContext, versionTarget);
                }

            default:
                return Fail(DownloadUrlFailureReason.UnsupportedInstallerType);
        }
    }

    private static IReadOnlyList<FE3Handler.SyncUpdatesResponse.Update> GetPackagedCandidates(
        Fe3CatalogClient.PackagedSelectionContext context,
        IEnumerable<FE3Handler.SyncUpdatesResponse.Update>? candidates = null
    ) => ArchSelection.OrderCandidatesByVersionAndArch(
        candidates ?? context.Candidates,
        c => c.FileName ?? c.PackageIdentityName,
        c => c.Version,
        context.ArchRid,
        isPackaged: true
    ).ToList();

    private static IReadOnlyList<UnpackagedInstaller> GetUnpackagedCandidates(
        Fe3CatalogClient.UnpackagedSelectionContext context
    ) => context.Candidates;

    internal static VersionListResult GetPackagedVersions(Fe3CatalogClient.PackagedSelectionContext context)
    {
        var versions = GetPackagedCandidates(context)
            .GroupBy(candidate => candidate.Version)
            // Keep Latest identical to automatic resolution; older versions choose their own best architecture.
            .Select((group, index) => index == 0 ? group.First() : GetPackagedCandidates(context, group)[0])
            .Select(c => new PackageVersionTarget(
                c.UpdateID,
                c.Version.ToString(),
                ArchSelection.ParseArchString(c.FileName ?? c.PackageIdentityName, isPackaged: true),
                c.FileName ?? c.PackageIdentityName
            ))
            .DistinctBy(v => v.Id, StringComparer.Ordinal)
            .ToList();
        return new(versions, versions.Count == 0 ? DownloadUrlFailureReason.ArchitectureIncompatible : null);
    }

    internal static VersionListResult GetUnpackagedVersions(Fe3CatalogClient.UnpackagedSelectionContext context)
    {
        var versions = GetUnpackagedCandidates(context)
            .Select(ToVersionTarget)
            .DistinctBy(v => v.Version, StringComparer.Ordinal)
            .ToList();
        return new(versions, versions.Count == 0 ? DownloadUrlFailureReason.ArchitectureIncompatible : null);
    }

    private static PackageVersionTarget ToVersionTarget(UnpackagedInstaller installer) =>
        new(
            $"{installer.Version}|{installer.architecture}|{installer.locale}|{installer.FileName}",
            installer.Version,
            string.Equals(installer.architecture, "neutral", StringComparison.OrdinalIgnoreCase)
                ? "neutral"
                : ArchSelection.ParseArchString(installer.architecture, isPackaged: false),
            installer.FileName
        );

    private async Task<(DownloadUrlResolution Resolution, bool FromCache)> ResolvePackagedOnceAsync(
        string productId,
        Market market,
        Lang language,
        string? archRid,
        bool ignoreDependencyFilter,
        PackageVersionTarget? versionTarget,
        bool fresh,
        CancellationToken cancellationToken
    )
    {
        var context = await _fe3.GetPackagedSelectionContextAsync(
            productId,
            new Fe3QueryOptions(market, language, archRid, Fresh: fresh),
            cancellationToken
        ).ConfigureAwait(false);
        if (context.Value is not { } selectionContext)
            return (DownloadUrlResolution.Fail(context.Failure), false);

        var resolved = await ResolvePackagedAsync(
            selectionContext,
            ignoreDependencyFilter,
            versionTarget,
            (update, dependencies) => GetDownloadEntryAsync(update, dependencies, selectionContext, market, language, cancellationToken),
            main => _logger.LogWarning(
                "FE3 bundle tree returned no dependencies | ProductId={ProductId} | Main={FileName} | Version={Version}",
                productId,
                main.FileName,
                main.Version
            )
        ).ConfigureAwait(false);
        return (resolved, selectionContext.IsCached);
    }

    private async Task<FileEntry?> GetDownloadEntryAsync(
        FE3Handler.SyncUpdatesResponse.Update update,
        IReadOnlyList<FileEntry> dependencies,
        Fe3CatalogClient.PackagedSelectionContext context,
        Market market,
        Lang language,
        CancellationToken cancellationToken
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            var info = await GetDownloadInfo(update, context, market, language, cancellationToken).ConfigureAwait(false);

            if (info.IsSuccess)
            {
                return new FileEntry(
                    FileName: update.FileName,
                    Url: info.Value.Package.Url,
                    Dependencies: dependencies,
                    Digest: info.Value.Package.Digest,
                    BlockmapUrl: info.Value.BlockmapCab?.Url,
                    BlockmapCabFileDigest: info.Value.BlockmapCab?.Digest
                );
            }

            // FE3 sometimes answers a build it lists with no download location; asking again usually works.
            if (attempt == DownloadInfoAttempts || cancellationToken.IsCancellationRequested)
                return null;
        }
    }

    internal static async Task<DownloadUrlResolution> ResolvePackagedAsync(
        Fe3CatalogClient.PackagedSelectionContext context,
        bool ignoreDependencyFilter,
        PackageVersionTarget? versionTarget,
        Func<FE3Handler.SyncUpdatesResponse.Update, IReadOnlyList<FileEntry>, Task<FileEntry?>> resolveEntry,
        Action<FE3Handler.SyncUpdatesResponse.Update>? missingDependencies = null
    )
    {
        var candidates = GetPackagedCandidates(context);
        if (versionTarget is not null)
        {
            var selected = candidates.FirstOrDefault(c => c.UpdateID == versionTarget.Id);
            if (selected is null)
                return DownloadUrlResolution.Fail(DownloadUrlFailureReason.SelectedVersionUnavailable);
            candidates = (FE3Handler.SyncUpdatesResponse.Update[])[selected];
        }

        if (candidates.Count == 0)
            return DownloadUrlResolution.Fail(DownloadUrlFailureReason.ArchitectureIncompatible);

        // Another architecture of the chosen version may resolve; an older version is not what was asked for.
        var version = candidates[0].Version;
        candidates = candidates.Where(c => c.Version == version).ToList();

        foreach (var main in candidates)
        {
            var arch = ArchSelection.ParseArchString(main.FileName ?? main.PackageIdentityName, isPackaged: true);
            var depArch = arch == "neutral" ? context.ArchRid : arch;
            var bundledDeps = context.SyncResponse.ResolveDependencies(main);
            if (bundledDeps.Count == 0)
                missingDependencies?.Invoke(main);

            var requiredDepUpdates = SelectDependencyUpdates(bundledDeps, depArch, ignoreDependencyFilter);
            var depResults = await Task.WhenAll(
                requiredDepUpdates.Select(dep => resolveEntry(dep, Array.Empty<FileEntry>()))
            ).ConfigureAwait(false);
            if (depResults.Any(r => r is null))
            {
                if (versionTarget is not null)
                    return DownloadUrlResolution.Fail(DownloadUrlFailureReason.DownloadInfoUnavailable);
                continue;
            }

            var mainEntry = await resolveEntry(main, depResults.Select(r => r!).ToList()).ConfigureAwait(false);
            if (mainEntry is not null)
                return new DownloadUrlResolution(mainEntry);
        }

        return DownloadUrlResolution.Fail(DownloadUrlFailureReason.DownloadInfoUnavailable);
    }

    internal static DownloadUrlResolution ResolveUnpackaged(
        Fe3CatalogClient.UnpackagedSelectionContext context,
        PackageVersionTarget? versionTarget
    )
    {
        UnpackagedInstaller installer;
        if (versionTarget is null)
        {
            var candidates = GetUnpackagedCandidates(context);
            if (candidates.Count == 0 || string.IsNullOrEmpty(candidates[0].InstallerUrl))
                return DownloadUrlResolution.Fail(DownloadUrlFailureReason.ArchitectureIncompatible);
            installer = candidates[0];
        }
        else
        {
            var selected = context.Installers
                .Where(i => ToVersionTarget(i).Id == versionTarget.Id)
                .Select(i => (UnpackagedInstaller?)i)
                .FirstOrDefault();
            if (selected is null)
                return DownloadUrlResolution.Fail(DownloadUrlFailureReason.SelectedVersionUnavailable);
            installer = selected.Value;
            if (string.IsNullOrEmpty(installer.InstallerUrl))
                return DownloadUrlResolution.Fail(DownloadUrlFailureReason.DownloadInfoUnavailable);
        }
        return new(new FileEntry(
            FileName: installer.FileName,
            Url: installer.InstallerUrl,
            Dependencies: Array.Empty<FileEntry>(),
            Sha256: installer.InstallerSha256
        ));
    }
}
