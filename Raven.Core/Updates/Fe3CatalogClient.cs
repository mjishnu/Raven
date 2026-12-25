using Microsoft.Extensions.Logging;
using Raven.Core.Catalog;
using Raven.Core.Downloads;
using Raven.Core.Packages;
using Raven.Core.Platform;
using Raven.Core.Settings;
using StoreListings.Library;
using UnpackagedInstaller = (string InstallerUrl, string FileName, string InstallerSwitches, string Version, string InstallerSha256, string architecture, string locale);

namespace Raven.Core.Updates;

/// <summary>
/// The FE3 query layer: asks the update service which builds of a product fit this device, up to
/// candidate filtering (no URL fetch), for the download resolver and for version checks. A product's
/// DCAT packages and FE3 builds come from <see cref="ProductCache"/> when it holds them. Register as
/// a singleton: it caches the FE3 cookie for the lifetime of the process.
/// </summary>
public sealed partial class Fe3CatalogClient : IStoreVersionLookup
{
    private readonly IArchitectureSelectorService _architecture;
    private readonly ILocaleService _locale;
    private readonly ILogger<Fe3CatalogClient> _logger;
    private readonly TimeProvider _time;
    private readonly ProductCache _cache;

    public Fe3CatalogClient(IArchitectureSelectorService architecture, ILocaleService locale, ILogger<Fe3CatalogClient> logger, TimeProvider time, ProductCache cache)
    {
        _architecture = architecture;
        _locale = locale;
        _logger = logger;
        _time = time;
        _cache = cache;
    }

    internal Func<string, Market, Lang, CancellationToken, Task<Result<IEnumerable<DCATPackage>>>> LoadCatalog { get; init; } =
        (productId, market, language, ct) => DCATPackage.GetPackagesAsync(productId, market, language, true, cancellationToken: ct);

    internal Func<IReadOnlyCollection<string>, FE3OSArch, CancellationToken, Task<Fe3Result<FE3Handler.SyncUpdatesResponse>>>? SyncBuilds { get; init; }

    internal sealed record PackagedSelectionContext(
        IReadOnlyList<FE3Handler.SyncUpdatesResponse.Update> Candidates,
        FE3OSArch OsArch,
        StoreListings.Library.Version OsVersion,
        string ArchRid,
        string HostArchRid,
        FE3Handler.SyncUpdatesResponse SyncResponse,
        StoreRing Ring,
        bool IsCached = false
    );

    /// <summary>An FE3 query's outcome: the value, or why there isn't one.</summary>
    public sealed record Fe3Result<T>(T? Value, DownloadUrlFailureReason Failure)
        where T : class
    {
        internal static Fe3Result<T> Ok(T value) => new(value, default);

        internal static Fe3Result<T> Fail(DownloadUrlFailureReason failure) => new(null, failure);
    }

    internal sealed record UnpackagedSelectionContext(
        IReadOnlyList<UnpackagedInstaller> Candidates,
        IReadOnlyList<UnpackagedInstaller> Installers
    );

    private static FE3OSArch GetOsArch(string archRid) =>
        archRid switch
        {
            "arm64" => FE3OSArch.ARM64,
            "x86" => FE3OSArch.X86,
            _ => FE3OSArch.AMD64,
        };

    // FE3 cookies carry an Expiration and are meant for reuse (SyncUpdates itself chains
    // NewCookie), so one per process saves a GetCookie round trip on every later sync.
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
        // An expiration that can't be parsed can't be honoured, so the cookie isn't kept.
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

    internal async Task<Fe3Result<PackagedSelectionContext>> GetPackagedSelectionContextAsync(
        string productId,
        Fe3QueryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        var (market, language, _, catalogPackages, fresh) = options;
        var resolvedOsVersion = SystemInfo.GetExactWindowsVersion();
        var resolvedArchRid = options.ArchRid ?? _architecture.SelectedArchRid;
        const DeviceFamily deviceFamily = Fe3Defaults.DeviceFamily;
        var ring = _locale.Ring;

        IReadOnlyList<DCATPackage> packages;
        if (catalogPackages is not null)
        {
            packages = catalogPackages.ToList();
        }
        else if (!fresh && _cache.GetCatalog(productId, market, language) is { } cachedCatalog)
        {
            packages = cachedCatalog;
        }
        else
        {
            var packageResult = await LoadCatalog(productId, market, language, cancellationToken).ConfigureAwait(false);
            if (!packageResult.IsSuccess)
            {
                LogStoreQueryFailed(packageResult.Exception, "DCAT packages", productId);
                return Fe3Result<PackagedSelectionContext>.Fail(DownloadUrlFailureReason.StoreQueryFailed);
            }

            packages = packageResult.Value.ToList();
            _cache.SetCatalog(productId, market, language, packages);
        }

        // A package without platform-dependency data can't be ruled out, so it doesn't block.
        if (!packages.Any(p => p.PlatformDependencies?.Any(pd => pd.MinVersion <= resolvedOsVersion) ?? true))
        {
            return Fe3Result<PackagedSelectionContext>.Fail(DownloadUrlFailureReason.OsVersionIncompatible);
        }

        var osArch = GetOsArch(resolvedArchRid);

        var (category, identities) = ReadCatalog(packages);
        if (identities.Length == 0)
            return Fe3Result<PackagedSelectionContext>.Fail(DownloadUrlFailureReason.StoreQueryFailed);

        var cachedBuilds = fresh ? null : _cache.GetBuilds(productId, market, language, ring);
        FE3Handler.SyncUpdatesResponse builds;
        if (cachedBuilds is not null)
        {
            builds = cachedBuilds;
        }
        else
        {
            if (category is null)
                return Fe3Result<PackagedSelectionContext>.Fail(DownloadUrlFailureReason.StoreQueryFailed);

            var sync = await SyncAsync(new[] { category }, market, language, osArch, resolvedOsVersion, productId, cancellationToken)
                .ConfigureAwait(false);
            if (sync.Value is not { } synced)
                return Fe3Result<PackagedSelectionContext>.Fail(sync.Failure);

            builds = synced;
            _cache.SetBuilds(productId, market, language, ring, builds);
        }

        var candidates = SelectCandidates(builds.Updates, identities, deviceFamily, resolvedOsVersion);

        return Fe3Result<PackagedSelectionContext>.Ok(
            new PackagedSelectionContext(
                candidates,
                osArch,
                resolvedOsVersion,
                resolvedArchRid,
                // A requested architecture is only a preference; without one, the user's setting also decides what can run.
                options.ArchRid is null ? resolvedArchRid : SystemInfo.GetSystemArchRid(),
                builds,
                ring,
                IsCached: cachedBuilds is not null
            )
        );
    }

    /// <summary>
    /// One FE3 sync for the given categories, with the process's cached cookie: a cached cookie the
    /// server rejects is dropped and the sync retried once with a fresh one.
    /// </summary>
    /// <param name="subject">What the sync is for, in log lines: a product ID or a count.</param>
    private async Task<Fe3Result<FE3Handler.SyncUpdatesResponse>> SyncAsync(
        IReadOnlyCollection<string> categories,
        Market market,
        Lang language,
        FE3OSArch osArch,
        StoreListings.Library.Version osVersion,
        string subject,
        CancellationToken cancellationToken
    )
    {
        if (SyncBuilds is { } replacement)
            return await replacement(categories, osArch, cancellationToken).ConfigureAwait(false);

        var (flightRing, flightingBranchName) = Fe3Defaults.GetFlight(_locale.Ring);

        Task<Result<FE3Handler.SyncUpdatesResponse>> Sync(FE3Handler.Cookie cookie) => FE3Handler.SyncUpdatesAsync(
            cookie,
            categories,
            language,
            market,
            Fe3Defaults.CurrentBranch,
            flightRing,
            flightingBranchName,
            osVersion,
            Fe3Defaults.DeviceFamily,
            cancellationToken,
            osArch
        );

        var cachedCookie = TryGetCachedCookie();
        FE3Handler.Cookie cookie;
        if (cachedCookie is not null)
        {
            cookie = cachedCookie;
        }
        else
        {
            var cookieResult = await FE3Handler.GetCookieAsync(cancellationToken).ConfigureAwait(false);
            if (!cookieResult.IsSuccess)
            {
                LogStoreQueryFailed(cookieResult.Exception, "FE3 cookie", subject);
                return Fe3Result<FE3Handler.SyncUpdatesResponse>.Fail(DownloadUrlFailureReason.StoreQueryFailed);
            }
            cookie = cookieResult.Value;
        }

        var fe3sync = await Sync(cookie).ConfigureAwait(false);

        // A cached cookie may have been rejected/expired server-side: retry once with a fresh one.
        if (!fe3sync.IsSuccess && cachedCookie is not null)
        {
            // FE3Handler wraps OperationCanceledException into a failed Result, so a user
            // cancel looks identical to a cookie rejection here. Don't discard a still-valid
            // cookie or issue a doomed retry with an already-cancelled token.
            if (cancellationToken.IsCancellationRequested)
                return Fe3Result<FE3Handler.SyncUpdatesResponse>.Fail(DownloadUrlFailureReason.StoreQueryFailed);

            LogCachedCookieRejected(fe3sync.Exception, subject);
            InvalidateCachedCookie(cachedCookie);
            var freshCookieResult = await FE3Handler.GetCookieAsync(cancellationToken).ConfigureAwait(false);
            if (!freshCookieResult.IsSuccess)
            {
                LogStoreQueryFailed(freshCookieResult.Exception, "FE3 cookie", subject);
                return Fe3Result<FE3Handler.SyncUpdatesResponse>.Fail(DownloadUrlFailureReason.StoreQueryFailed);
            }
            fe3sync = await Sync(freshCookieResult.Value).ConfigureAwait(false);
        }

        if (!fe3sync.IsSuccess)
        {
            if (!cancellationToken.IsCancellationRequested)
                LogStoreQueryFailed(fe3sync.Exception, "FE3 SyncUpdates", subject);
            return Fe3Result<FE3Handler.SyncUpdatesResponse>.Fail(DownloadUrlFailureReason.StoreQueryFailed);
        }

        // Roll the cache forward with the server-refreshed cookie from this sync.
        CacheCookie(fe3sync.Value.NewCookie);
        return Fe3Result<FE3Handler.SyncUpdatesResponse>.Ok(fe3sync.Value);
    }

    /// <summary>
    /// The newest build of one app in a sync's packages, for its architecture. A batched sync holds
    /// several apps' packages, so the app's own identities (from DCAT) pick its packages out.
    /// </summary>
    internal static Fe3Result<string> LatestVersion(
        IEnumerable<FE3Handler.SyncUpdatesResponse.Update> updates,
        string?[] identities,
        string archRid,
        string hostArchRid,
        StoreListings.Library.Version osVersion
    ) => Newest(SelectCandidates(updates, identities, Fe3Defaults.DeviceFamily, osVersion), archRid, hostArchRid);

    /// <summary>The FE3 category and the product's own package identities, from its DCAT packages.</summary>
    private static (string? Category, string[] Identities) ReadCatalog(IEnumerable<DCATPackage> packages) => (
        packages.Select(p => p.WuCategoryId).FirstOrDefault(c => !string.IsNullOrEmpty(c)),
        packages.Select(p => p.PackageIdentityName).Where(n => !string.IsNullOrEmpty(n)).ToArray()
    );

    /// <summary>The architecture a package itself declares; neutral for most bundles.</summary>
    internal static string GetPackageArch(FE3Handler.SyncUpdatesResponse.Update package) =>
        ArchSelection.ParseArchString(package.FileName ?? package.PackageIdentityName, isPackaged: true);

    /// <summary>
    /// The architecture a package's app runs as: its own, or for a bundle that of the app Windows picks
    /// inside it for the host, whatever is installed. Null when nothing in the bundle fits.
    /// </summary>
    internal static string? GetAppArch(FE3Handler.SyncUpdatesResponse.Update package, string hostArchRid)
    {
        var arch = GetPackageArch(package);
        if (arch != "neutral" || package.BundledPackages.Count == 0)
            return arch;

        var bundled = package.BundledPackages.Select(name => ArchSelection.ParseArchString(name, isPackaged: true)).ToHashSet();
        return ArchSelection.GetArchPriorities(hostArchRid, isPackaged: true).FirstOrDefault(bundled.Contains);
    }

    /// <summary>
    /// The builds the host can run, newest first; the requested architecture breaks ties. Bundles with no
    /// app that fits are left out.
    /// </summary>
    internal static IEnumerable<FE3Handler.SyncUpdatesResponse.Update> OrderRunnable(
        IEnumerable<FE3Handler.SyncUpdatesResponse.Update> candidates,
        string archRid,
        string hostArchRid
    )
    {
        var preference = ArchSelection.GetArchPriorities(archRid, isPackaged: true)
            .Union(ArchSelection.GetArchPriorities(hostArchRid, isPackaged: true))
            .ToList();
        return candidates
            .Select(c => (Build: c, Rank: preference.IndexOf(GetAppArch(c, hostArchRid) ?? string.Empty)))
            .Where(x => x.Rank >= 0)
            .OrderByDescending(x => x.Build.Version)
            .ThenBy(x => x.Rank)
            .Select(x => x.Build);
    }

    private static Fe3Result<string> Newest(
        IEnumerable<FE3Handler.SyncUpdatesResponse.Update> candidates, string archRid, string hostArchRid)
    {
        var best = OrderRunnable(candidates, archRid, hostArchRid).FirstOrDefault();
        return best is null
            ? Fe3Result<string>.Fail(DownloadUrlFailureReason.ArchitectureIncompatible)
            : Fe3Result<string>.Ok(best.Version.ToString());
    }

    /// <summary>
    /// The product's own app packages that can run on this device, newest first. FE3 also returns the
    /// product's optional packages, which install only on top of the app, so only the identities DCAT
    /// lists for the product count; DCAT may capitalise them.
    /// </summary>
    /// <param name="mainIdentities">DCAT's package identity names.</param>
    internal static List<FE3Handler.SyncUpdatesResponse.Update> SelectCandidates(
        IEnumerable<FE3Handler.SyncUpdatesResponse.Update> updates,
        string?[] mainIdentities,
        DeviceFamily deviceFamily,
        StoreListings.Library.Version osVersion
    )
    {
        var identities = mainIdentities.OfType<string>().Where(name => name.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return updates
            .Where(t =>
                !t.IsFramework
                && identities.Contains(t.PackageIdentityName)
                && t.TargetPlatforms.Any(p =>
                    (p.Family == deviceFamily || p.Family == DeviceFamily.Universal)
                    && p.MinVersion <= osVersion
                )
            )
            .OrderByDescending(t => t.Version)
            .ToList();
    }

    internal async Task<Fe3Result<UnpackagedSelectionContext>> GetUnpackagedSelectionContextAsync(
        string productId,
        Fe3QueryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        var (market, language, _, _, _) = options;
        var resolvedArchRid = options.ArchRid ?? _architecture.SelectedArchRid;

        var unpackagedResult = await StoreEdgeFDProduct.GetUnpackagedInstall(
            productId,
            market,
            cancellationToken
        ).ConfigureAwait(false);

        if (ClassifyUnpackagedLookup(unpackagedResult) is { } failure)
        {
            if (!unpackagedResult.IsSuccess)
                LogStoreQueryFailed(unpackagedResult.Exception, "StoreEdge unpackaged installers", productId);
            return Fe3Result<UnpackagedSelectionContext>.Fail(failure);
        }

        return CreateUnpackagedSelectionContext(unpackagedResult.Value, resolvedArchRid, language, market);
    }

    internal static Fe3Result<UnpackagedSelectionContext> CreateUnpackagedSelectionContext(
        IReadOnlyList<UnpackagedInstaller> installers,
        string archRid,
        Lang language,
        Market market
    )
    {
        // Locale preferences must only compete among compatible installers.
        var compatible = ArchSelection.OrderCandidatesByVersionAndArch(
            installers,
            i => i.architecture,
            i => StoreListings.Library.Version.TryParse(i.Version, null, out var v) ? v : default,
            archRid,
            isPackaged: false
        ).ToList();
        var candidates = FilterByLocale(compatible, language, market).ToList();

        // An exact target may still exist outside today's locale-filtered candidates.
        // Leave empty-list handling to the automatic resolver and version listing.
        return Fe3Result<UnpackagedSelectionContext>.Ok(new(candidates, installers));
    }

    internal static DownloadUrlFailureReason? ClassifyUnpackagedLookup<T>(Result<List<T>> result) =>
        !result.IsSuccess ? DownloadUrlFailureReason.StoreQueryFailed
            : result.Value == null || result.Value.Count == 0 ? DownloadUrlFailureReason.NoInstallerAvailable : null;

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

    public async Task<Fe3Result<string>> GetLatestPackagedVersionAsync(
        string productId,
        IReadOnlyList<DCATPackage>? catalogPackages,
        Market market,
        Lang language,
        string archRid,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await GetPackagedSelectionContextAsync(
            productId, new Fe3QueryOptions(market, language, archRid, catalogPackages), cancellationToken
        ).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result.Value is { } selectionContext
            ? Newest(selectionContext.Candidates, selectionContext.ArchRid, selectionContext.HostArchRid)
            : Fe3Result<string>.Fail(result.Failure);
    }


    /// <summary>Looks the apps up in one FE3 sync; the caller decides how many apps share a call.</summary>
    public async Task<IReadOnlyDictionary<string, Fe3Result<string>>> GetLatestPackagedVersionsAsync(
        IReadOnlyList<StoreVersionQuery> apps,
        Market market,
        Lang language,
        CancellationToken cancellationToken
    )
    {
        var results = new Dictionary<string, Fe3Result<string>>(StringComparer.OrdinalIgnoreCase);
        var osVersion = SystemInfo.GetExactWindowsVersion();

        var queries = new List<(StoreVersionQuery App, string Category, string[] Identities)>();
        foreach (var app in apps)
        {
            var (category, identities) = ReadCatalog(app.CatalogPackages);
            // Without its own identity an app would claim the other apps' packages in a shared sync.
            if (category is null || identities.Length == 0)
                results[app.ProductId] = Fe3Result<string>.Fail(DownloadUrlFailureReason.StoreQueryFailed);
            else
                queries.Add((app, category, identities));
        }

        if (queries.Count == 0)
            return results;

        // FE3 returns every architecture's builds whichever one the request names.
        var categories = queries.Select(q => q.Category).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var sync = await SyncAsync(categories, market, language, GetOsArch(_architecture.SelectedArchRid), osVersion,
            $"{queries.Count} products", cancellationToken).ConfigureAwait(false);
        foreach (var query in queries)
        {
            results[query.App.ProductId] = sync.Value is { } synced
                ? LatestVersion(synced.Updates, query.Identities, query.App.ArchRid, SystemInfo.GetSystemArchRid(), osVersion)
                : Fe3Result<string>.Fail(sync.Failure);
        }

        return results;
    }
}
