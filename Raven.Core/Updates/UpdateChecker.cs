using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Raven.Core.Packages;
using StoreListings.Library;

namespace Raven.Core.Updates;

/// <summary>
/// Updates found, the number of installed apps whose lookup failed, and the number of installed apps
/// the Store lists. Store-signed packages without a listing (system components) are in neither count.
/// <c>LookupFailure</c> is why a Store lookup failed, if one did.
/// </summary>
public sealed record UpdateCheckResult(List<AvailableUpdate> Updates, int FailedCount, int TotalCount,
    Exception? LookupFailure = null);

/// <summary>
/// Finds updates for the installed Store-signed packaged apps in three stages that run side by side:
/// Store lookups, DCAT lookups, then <see cref="UpdateDetector.CheckManyAsync"/> with FE3. Each
/// stage works on whichever batches are ready.
/// </summary>
public sealed partial class UpdateChecker
{
    private const int LOOKUP_BATCH_SIZE = 5;
    private const int CONCURRENT_REQUESTS = 4;

    private readonly UpdateDetector _detector;
    private readonly IInstalledPackages _installed;
    private readonly ILogger<UpdateChecker> _logger;

    internal Func<List<string>, Market, Lang, CancellationToken, Task<Result<List<StoreEdgeFDProduct>>>> LoadProducts { get; init; } =
        (families, market, language, ct) => StoreEdgeFDProduct.GetProductsByIdTypeAsync(
            families, StoreIdType.PackageFamilyName, DeviceFamily.Desktop, market, language, cancellationToken: ct);
    internal Func<IEnumerable<string>, Market, Lang, CancellationToken, Task<Result<IEnumerable<DCATPackage.DCATProduct>>>> LoadPackages { get; init; } =
        (ids, market, language, ct) => DCATPackage.GetMultiplePackagesAsync(ids, market, language, true, ct);

    public UpdateChecker(UpdateDetector detector, IInstalledPackages installed, ILogger<UpdateChecker> logger)
    {
        _detector = detector;
        _installed = installed;
        _logger = logger;
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(
        IProgress<(int completed, int total)>? progress,
        CancellationToken ct,
        Market market = Market.US,
        Lang language = Lang.en
    )
    {
        var installedByPfn = (await _installed.GetStoreAppsAsync(ct).ConfigureAwait(false))
            .ToDictionary(a => a.PackageFamilyName, StringComparer.OrdinalIgnoreCase);

        var results = new List<AvailableUpdate>();
        var counts = new object();
        int completed = 0;
        int total = installedByPfn.Count;
        int failed = 0;
        int listed = 0;
        int unlisted = 0;

        var batches = installedByPfn.Keys.Chunk(LOOKUP_BATCH_SIZE).Select(batch => batch.ToList()).ToList();
        var listings = Channel.CreateUnbounded<(List<string> Batch, Result<List<StoreEdgeFDProduct>> Result)>();
        var checkables = Channel.CreateUnbounded<List<(InstalledAppQuery Query, StoreEdgeFDProduct Product)>>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var options = new ParallelOptions { MaxDegreeOfParallelism = CONCURRENT_REQUESTS, CancellationToken = stop.Token };

        Exception? stageFailure = null;
        Exception? lookupFailure = null;
        try
        {
            await Task.WhenAll(
                RunStageAsync(() => Parallel.ForEachAsync(batches, options, FindListingsAsync), () => listings.Writer.TryComplete()),
                RunStageAsync(() => Parallel.ForEachAsync(listings.Reader.ReadAllAsync(stop.Token), options, ReadCatalogAsync), () => checkables.Writer.TryComplete()),
                RunStageAsync(() => Parallel.ForEachAsync(checkables.Reader.ReadAllAsync(stop.Token), options, CheckVersionsAsync), () => { })
            ).ConfigureAwait(false);
        }
        catch when (stageFailure is not null)
        {
            // The other stages end cancelled; the failure that stopped them is the one to report.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(stageFailure);
        }

        async Task RunStageAsync(Func<Task> work, Action complete)
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (ex is not OperationCanceledException)
                    Interlocked.CompareExchange(ref stageFailure, ex, null);
                stop.Cancel();
                throw;
            }
            finally
            {
                complete();
            }
        }

        async ValueTask FindListingsAsync(List<string> batch, CancellationToken token)
        {
            Result<List<StoreEdgeFDProduct>> result;
            try
            {
                result = await LoadProducts(batch, market, language, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogStoreLookupFailed(ex, batch.Count);
                result = Result<List<StoreEdgeFDProduct>>.Failure(ex);
            }
            await listings.Writer.WriteAsync((batch, result), token).ConfigureAwait(false);
        }

        async ValueTask ReadCatalogAsync((List<string> Batch, Result<List<StoreEdgeFDProduct>> Result) listing, CancellationToken token)
        {
            var (batch, batchResult) = listing;
            if (!batchResult.IsSuccess)
            {
                Interlocked.CompareExchange(ref lookupFailure, batchResult.Exception, null);
                foreach (var pfn in batch)
                    LogUnchecked(pfn, "the Store lookup failed");
                Record(batch.Count, listedApps: 0, failedApps: batch.Count, unlistedApps: 0);
                return;
            }

            // Responses can omit families, duplicate products, or include other listings.
            var requestedFamilies = batch.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var productsByPfn = batchResult.Value
                .Where(product => product.PackageFamilyName is { } family && requestedFamilies.Contains(family))
                .GroupBy(product => product.PackageFamilyName!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

            var packagedIds = productsByPfn.Values
                .Where(p => p.InstallerType == InstallerType.Packaged)
                .Select(p => p.ProductId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var dcatLookup = new Dictionary<string, IEnumerable<DCATPackage>>(StringComparer.OrdinalIgnoreCase);
            if (packagedIds.Count > 0)
            {
                try
                {
                    var dcatResult = await LoadPackages(packagedIds, market, language, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (dcatResult.IsSuccess)
                    {
                        foreach (var dcatProduct in dcatResult.Value)
                            dcatLookup[dcatProduct.ProductId] = dcatProduct.Packages;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogDcatLookupFailed(ex, packagedIds.Count);
                }
            }

            var checkable = new List<(InstalledAppQuery Query, StoreEdgeFDProduct Product)>();
            int uncheckable = 0, unlistedHere = 0;
            foreach (var pfn in batch)
            {
                var product = productsByPfn.GetValueOrDefault(pfn);
                var query = Classify(installedByPfn[pfn], product, dcatLookup);
                if (query is not null)
                {
                    checkable.Add((query, product!));
                    continue;
                }

                if (product is null)
                    unlistedHere++;
                else
                    uncheckable++;
            }

            if (uncheckable + unlistedHere > 0)
                Record(uncheckable + unlistedHere, listedApps: uncheckable, failedApps: uncheckable, unlistedApps: unlistedHere);

            if (checkable.Count > 0)
                await checkables.Writer.WriteAsync(checkable, token).ConfigureAwait(false);
        }

        async ValueTask CheckVersionsAsync(List<(InstalledAppQuery Query, StoreEdgeFDProduct Product)> checkable, CancellationToken token)
        {
            var checks = await _detector
                .CheckManyAsync(checkable.Select(c => c.Query).ToList(), market, language, token)
                .ConfigureAwait(false);
            var found = new List<AvailableUpdate>();
            var unreadable = 0;
            for (var i = 0; i < checkable.Count; i++)
            {
                var (query, product) = checkable[i];
                if (checks[i].State == UpdateState.CheckFailed)
                {
                    LogUnchecked(query.Installed.PackageFamilyName, "no version could be read for this device");
                    unreadable++;
                }
                else if (checks[i].HasUpdate)
                {
                    found.Add(ToUpdate(query.Installed, product, checks[i]));
                }
            }
            Record(checkable.Count, listedApps: checkable.Count, failedApps: unreadable, unlistedApps: 0, found);
        }

        void Record(int apps, int listedApps, int failedApps, int unlistedApps, List<AvailableUpdate>? found = null)
        {
            lock (counts)
            {
                listed += listedApps;
                failed += failedApps;
                unlisted += unlistedApps;
                if (found is not null)
                    results.AddRange(found);
                completed += apps;
                progress?.Report((completed, total));
            }
        }

        // A Store that lists none of the installed apps gave no answer; that is a failed check, not
        // a device without Store apps.
        if (listed == 0 && unlisted > 0)
        {
            LogNothingListed(unlisted);
            failed += unlisted;
            unlisted = 0;
        }

        return new(results, failed, total - unlisted, lookupFailure);
    }

    /// <summary>
    /// The FE3 query for one installed family, or null when it can't be checked; logs why it can't.
    /// A family the Store doesn't list (no product) is not a Store app, so that is no failure.
    /// </summary>
    private InstalledAppQuery? Classify(
        InstalledPackage installed,
        StoreEdgeFDProduct? product,
        Dictionary<string, IEnumerable<DCATPackage>> catalogPackages
    )
    {
        var family = installed.PackageFamilyName;

        // Store-signed but not a Store product, such as the WinGet sources and Windows Security:
        // there is nothing to check, now or on a retry.
        if (product is null)
        {
            LogUnlisted(family);
            return null;
        }

        // Only a packaged listing with catalog packages can be looked up in FE3.
        if (product.InstallerType != InstallerType.Packaged)
        {
            LogUnchecked(family, "the Store listing is not a packaged app");
            return null;
        }

        if (!catalogPackages.TryGetValue(product.ProductId, out var packages))
        {
            LogUnchecked(family, "the catalog returned no packages");
            return null;
        }

        return new InstalledAppQuery(product.ProductId, installed, packages.ToList());
    }

    private static AvailableUpdate ToUpdate(InstalledPackage installed, StoreEdgeFDProduct product, UpdateCheck check) => new(
        PackageFamilyName: installed.PackageFamilyName,
        ProductId: product.ProductId,
        Title: product.Title,
        LogoUrl: product.Logo?.Url,
        PublisherName: product.PublisherName,
        InstalledVersion: installed.Version.ToString(),
        StoreVersion: check.StoreVersion!,
        RevisionId: product.RevisionId,
        IsBundle: product.IsBundle,
        InstalledArchRid: installed.UpdateArchRid,
        IsRegistrationPending: check.State == UpdateState.PendingRestart
    );


    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Update check: Store lookup failed for a batch of {Count} apps")]
    private partial void LogStoreLookupFailed(Exception exception, int count);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Update check: DCAT lookup failed for {Count} products")]
    private partial void LogDcatLookupFailed(Exception exception, int count);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "Update check: couldn't check {PackageFamilyName}: {Reason}")]
    private partial void LogUnchecked(string packageFamilyName, string reason);

    [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "Update check: {PackageFamilyName} has no Store listing; skipped")]
    private partial void LogUnlisted(string packageFamilyName);

    [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "Update check: the Store listed none of the {Count} installed apps it was asked about")]
    private partial void LogNothingListed(int count);
}
