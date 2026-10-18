using Microsoft.Extensions.Logging;
using Raven.Core.Downloads;
using Raven.Core.Packages;
using Raven.Core.Platform;
using Raven.Core.Settings;
using StoreListings.Library;

namespace Raven.Core.Updates;

/// <summary>
/// Queries the fe3cr endpoint up to the candidate-filtering stage (no URL fetch)
/// to determine the latest available version for a given product.
/// Can be reused from any page that needs version information. Register as a singleton: it
/// caches the FE3 cookie for the lifetime of the process.
/// </summary>
public sealed partial class VersionCheckService : IStoreVersionLookup
{
    private readonly IArchitectureSelectorService _architecture;
    private readonly ILogger<VersionCheckService> _logger;
    private readonly TimeProvider _time;

    public VersionCheckService(IArchitectureSelectorService architecture, ILogger<VersionCheckService> logger, TimeProvider time)
    {
        _architecture = architecture;
        _logger = logger;
        _time = time;
    }

    internal sealed record PackagedSelectionContext(
        IReadOnlyList<FE3Handler.SyncUpdatesResponse.Update> Candidates,
        FE3Handler.Cookie NewCookie,
        FE3OSArch OsArch,
        StoreListings.Library.Version OsVersion,
        string ArchRid,
        FE3Handler.SyncUpdatesResponse SyncResponse
    );

    internal sealed record UnpackagedSelectionContext(
        string InstallerUrl,
        string FileName,
        string Version,
        string InstallerSha256,
        string Architecture
    );

    private static FE3OSArch GetOsArch(string archRid) =>
        archRid switch
        {
            "arm64" => FE3OSArch.ARM64,
            "x86" => FE3OSArch.X86,
            _ => FE3OSArch.AMD64,
        };

    // FE3 cookies carry an Expiration and are protocol-sanctioned for reuse (SyncUpdates
    // itself chains NewCookie). Caching one per process skips a GetCookie SOAP round trip
    // (~100-400ms) on every install / version check after the first; "Update all" of N apps
    // issues ~1 GetCookie instead of N.
    private readonly object _cookieLock = new();
    private FE3Handler.Cookie? _cachedCookie;
    private DateTimeOffset _cachedCookieExpiryUtc;

    private FE3Handler.Cookie? TryGetCachedCookie()
    {
        lock (_cookieLock)
        {
            return _cachedCookie is not null
                && _time.GetUtcNow() < _cachedCookieExpiryUtc - TimeSpan.FromMinutes(5)
                ? _cachedCookie
                : null;
        }
    }

    private void CacheCookie(FE3Handler.Cookie cookie)
    {
        // Unparseable expiration: don't cache — behavior stays exactly as before.
        if (!DateTimeOffset.TryParse(
                cookie.Expiration,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal
                    | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var expiry))
            return;
        lock (_cookieLock)
        {
            _cachedCookie = cookie;
            _cachedCookieExpiryUtc = expiry;
        }
    }

    private void InvalidateCachedCookie(FE3Handler.Cookie cookie)
    {
        lock (_cookieLock)
        {
            if (ReferenceEquals(_cachedCookie, cookie))
                _cachedCookie = null;
        }
    }

    internal async Task<PackagedSelectionContext?> GetPackagedSelectionContextAsync(
        string productId,
        CancellationToken cancellationToken = default,
        IEnumerable<DCATPackage>? prefetchedPackages = null,
        DeviceFamily deviceFamily = DeviceFamily.Desktop,
        Market market = Market.US,
        Lang language = Lang.en,
        string flightRing = "Retail",
        string flightingBranchName = "Retail",
        string currentBranch = "ge_release",
        StoreListings.Library.Version? osVersion = null,
        string? archRid = null,
        Action<DownloadUrlFailureReason>? onFailure = null
    )
    {
        var resolvedOsVersion = osVersion ?? SystemInfo.GetExactWindowsVersion();
        var resolvedArchRid = archRid ?? _architecture.SelectedArchRid;

        IReadOnlyList<DCATPackage> packages;
        if (prefetchedPackages != null)
        {
            packages = prefetchedPackages.ToList();
        }
        else
        {
            var packageResult = await DCATPackage.GetPackagesAsync(
                productId,
                market,
                language,
                true,
                cancellationToken
            );

            if (!packageResult.IsSuccess)
            {
                LogStoreQueryFailed(packageResult.Exception, "DCAT packages", productId);
                onFailure?.Invoke(DownloadUrlFailureReason.StoreQueryFailed);
                return null;
            }

            packages = packageResult.Value.ToList();
        }

        // A package without platform-dependency data can't be ruled out, so it doesn't block.
        if (!packages.Any(p => p.PlatformDependencies?.Any(pd => pd.MinVersion <= resolvedOsVersion) ?? true))
        {
            onFailure?.Invoke(DownloadUrlFailureReason.OsVersionIncompatible);
            return null;
        }

        var osArch = GetOsArch(resolvedArchRid);

        var cachedCookie = TryGetCachedCookie();
        FE3Handler.Cookie fe3Cookie;
        if (cachedCookie is not null)
        {
            fe3Cookie = cachedCookie;
        }
        else
        {
            var cookieResult = await FE3Handler.GetCookieAsync(cancellationToken);
            if (!cookieResult.IsSuccess)
            {
                LogStoreQueryFailed(cookieResult.Exception, "FE3 cookie", productId);
                onFailure?.Invoke(DownloadUrlFailureReason.StoreQueryFailed);
                return null;
            }
            fe3Cookie = cookieResult.Value;
        }

        var wuCategoryId = packages[0].WuCategoryId;
        if (string.IsNullOrEmpty(wuCategoryId))
        {
            onFailure?.Invoke(DownloadUrlFailureReason.StoreQueryFailed);
            return null;
        }

        var fe3sync = await FE3Handler.SyncUpdatesAsync(
            fe3Cookie,
            wuCategoryId,
            language,
            market,
            currentBranch,
            flightRing,
            flightingBranchName,
            resolvedOsVersion,
            deviceFamily,
            cancellationToken,
            osArch
        );

        // A cached cookie may have been rejected/expired server-side: retry once with a fresh one.
        if (!fe3sync.IsSuccess && cachedCookie is not null)
        {
            // FE3Handler wraps OperationCanceledException into a failed Result, so a user
            // cancel looks identical to a cookie rejection here. Don't discard a still-valid
            // cookie or issue a doomed retry with an already-cancelled token.
            if (cancellationToken.IsCancellationRequested)
            {
                onFailure?.Invoke(DownloadUrlFailureReason.StoreQueryFailed);
                return null;
            }

            LogCachedCookieRejected(fe3sync.Exception, productId);
            InvalidateCachedCookie(cachedCookie);
            var freshCookieResult = await FE3Handler.GetCookieAsync(cancellationToken);
            if (!freshCookieResult.IsSuccess)
            {
                LogStoreQueryFailed(freshCookieResult.Exception, "FE3 cookie", productId);
                onFailure?.Invoke(DownloadUrlFailureReason.StoreQueryFailed);
                return null;
            }
            fe3sync = await FE3Handler.SyncUpdatesAsync(
                freshCookieResult.Value,
                wuCategoryId,
                language,
                market,
                currentBranch,
                flightRing,
                flightingBranchName,
                resolvedOsVersion,
                deviceFamily,
                cancellationToken,
                osArch
            );
        }

        if (!fe3sync.IsSuccess)
        {
            if (!cancellationToken.IsCancellationRequested)
                LogStoreQueryFailed(fe3sync.Exception, "FE3 SyncUpdates", productId);
            onFailure?.Invoke(DownloadUrlFailureReason.StoreQueryFailed);
            return null;
        }

        // Roll the cache forward with the server-refreshed cookie from this sync.
        CacheCookie(fe3sync.Value.NewCookie);

        var updates = fe3sync.Value.Updates.ToList();
        var candidates = updates
            .Where(t =>
                !t.IsFramework
                && t.TargetPlatforms.Any(p =>
                    (p.Family == deviceFamily || p.Family == DeviceFamily.Universal)
                    && p.MinVersion <= resolvedOsVersion
                )
            )
            .OrderByDescending(t => t.Version)
            .ToList();

        return new PackagedSelectionContext(
            candidates,
            fe3sync.Value.NewCookie,
            osArch,
            resolvedOsVersion,
            resolvedArchRid,
            fe3sync.Value
        );
    }

    internal async Task<UnpackagedSelectionContext?> GetUnpackagedSelectionContextAsync(
        string productId,
        CancellationToken cancellationToken = default,
        Market market = Market.US,
        Lang language = Lang.en,
        string? archRid = null,
        Action<DownloadUrlFailureReason>? onFailure = null
    )
    {
        var resolvedArchRid = archRid ?? _architecture.SelectedArchRid;

        var unpackagedResult = await StoreEdgeFDProduct.GetUnpackagedInstall(
            productId,
            market,
            cancellationToken
        );

        if (!unpackagedResult.IsSuccess || unpackagedResult.Value == null || unpackagedResult.Value.Count == 0)
        {
            onFailure?.Invoke(DownloadUrlFailureReason.NoInstallerAvailable);
            return null;
        }

        var bestCandidate = ArchSelection.OrderCandidatesByVersionAndArch(
            FilterByLocale(unpackagedResult.Value, language, market),
            i => i.architecture,
            i => StoreListings.Library.Version.TryParse(i.Version, null, out var v) ? v : default,
            resolvedArchRid,
            isPackaged: false
        ).FirstOrDefault();

        if (!string.IsNullOrEmpty(bestCandidate.InstallerUrl))
        {
            return new UnpackagedSelectionContext(
                bestCandidate.InstallerUrl,
                bestCandidate.FileName,
                bestCandidate.Version,
                bestCandidate.InstallerSha256,
                bestCandidate.architecture
            );
        }

        onFailure?.Invoke(DownloadUrlFailureReason.ArchitectureIncompatible);
        return null;
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Store query failed: {Query} for {ProductId}")]
    private partial void LogStoreQueryFailed(Exception? exception, string query, string productId);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "FE3 rejected the cached cookie for {ProductId}; retrying with a fresh one")]
    private partial void LogCachedCookieRejected(Exception? exception, string productId);

    private static IEnumerable<(
        string InstallerUrl,
        string FileName,
        string InstallerSwitches,
        string Version,
        string InstallerSha256,
        string architecture,
        string locale
    )> FilterByLocale(
        IReadOnlyList<(
            string InstallerUrl,
            string FileName,
            string InstallerSwitches,
            string Version,
            string InstallerSha256,
            string architecture,
            string locale
        )> candidates,
        Lang language,
        Market market
    )
    {
        var langStr = language.ToString().ToLowerInvariant();
        var marketStr = market.ToString().ToLowerInvariant();
        var targetLocale = $"{langStr}-{marketStr}";

        // 1. Target locale match (exact locale like "en-us" or language prefix like "en" / "en-*")
        var exactMatches = candidates.Where(c => c.locale == targetLocale).ToList();
        if (exactMatches.Count > 0)
            return exactMatches;

        var langMatches = candidates.Where(c => c.locale == langStr || c.locale.StartsWith($"{langStr}-", StringComparison.CurrentCulture)).ToList();
        if (langMatches.Count > 0)
            return langMatches;

        // 2. English fallback
        var englishMatches = candidates.Where(c => c.locale == "en" || c.locale.StartsWith("en-", StringComparison.CurrentCulture)).ToList();
        if (englishMatches.Count > 0)
            return englishMatches;

        // 3. Fallback to empty/unspecified locale ("")
        var unspecified = candidates.Where(c => string.IsNullOrEmpty(c.locale)).ToList();
        if (unspecified.Count > 0)
            return unspecified;

        // 4. Fallback to all candidates if none matched
        return candidates;
    }

    Task<string?> IStoreVersionLookup.GetLatestPackagedVersionAsync(
        string productId,
        IReadOnlyList<DCATPackage>? catalogPackages,
        Market market,
        Lang language,
        string? archRid,
        CancellationToken cancellationToken
    ) =>
        GetLatestVersionAsync(
            productId,
            InstallerType.Packaged,
            cancellationToken,
            prefetchedPackages: catalogPackages,
            market: market,
            language: language,
            archRid: archRid
        );

    /// <summary>
    /// Returns the latest available version string for the given product,
    /// or <c>null</c> if the version could not be determined.
    /// </summary>
    /// <param name="archRid">The architecture to look for; null means the user's preferred one.</param>
    public async Task<string?> GetLatestVersionAsync(
        string productId,
        InstallerType installerType,
        CancellationToken cancellationToken = default,
        IEnumerable<DCATPackage>? prefetchedPackages = null,
        DeviceFamily deviceFamily = DeviceFamily.Desktop,
        Market market = Market.US,
        Lang language = Lang.en,
        string flightRing = "Retail",
        string flightingBranchName = "Retail",
        string currentBranch = "ge_release",
        string? archRid = null
    )
    {
        var osVersion = SystemInfo.GetExactWindowsVersion();
        archRid ??= _architecture.SelectedArchRid;

        switch (installerType)
        {
            case InstallerType.Packaged:
                {
                    var selectionContext = await GetPackagedSelectionContextAsync(
                        productId,
                        cancellationToken,
                        prefetchedPackages,
                        deviceFamily,
                        market,
                        language,
                        flightRing,
                        flightingBranchName,
                        currentBranch,
                        osVersion,
                        archRid
                    );

                    if (selectionContext is null)
                        return null;

                    var bestMatch = ArchSelection.OrderCandidatesByVersionAndArch(
                        selectionContext.Candidates,
                        c => c.FileName ?? c.PackageIdentityName,
                        c => c.Version,
                        selectionContext.ArchRid,
                        isPackaged: true
                    ).FirstOrDefault();

                    return bestMatch?.Version.ToString();
                }

            case InstallerType.Unpackaged:
                {
                    var selectionContext = await GetUnpackagedSelectionContextAsync(
                        productId,
                        cancellationToken,
                        market,
                        language,
                        archRid
                    );

                    return selectionContext?.Version;
                }

            default:
                return null;
        }
    }
}
