using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Raven.Core.Packages;
using StoreListings.Library;

namespace Raven.Core.Updates;

/// <summary>
/// Updates found, the number of installed apps whose lookup failed, and the number of installed apps
/// the Store lists. Store-signed packages without a listing (system components) are in neither count.
/// </summary>
public sealed record UpdateCheckResult(List<AvailableUpdate> Updates, int FailedCount, int TotalCount);

/// <summary>
/// Finds updates for the installed Store-signed packaged apps, batching the Store and DCAT lookups
/// and applying <see cref="UpdateDetector"/> to each.
/// </summary>
public sealed partial class UpdateChecker
{
    private const int LOOKUP_BATCH_SIZE = 5;

    private readonly UpdateDetector _detector;
    private readonly IInstalledPackages _installed;
    private readonly ILogger<UpdateChecker> _logger;

    internal Func<List<string>, Market, Lang, CancellationToken, Task<Result<List<StoreEdgeFDProduct>>>> LoadProducts { get; init; } =
        (families, market, language, ct) => StoreEdgeFDProduct.GetProductsByIdTypeAsync(
            families, StoreIdType.PackageFamilyName, DeviceFamily.Desktop, market, language, ct);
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
        // One query for every installed app; products are matched to it by family name.
        var installedByPfn = (await _installed.GetStoreAppsAsync(ct).ConfigureAwait(false))
            .ToDictionary(a => a.PackageFamilyName, StringComparer.OrdinalIgnoreCase);

        var pfns = installedByPfn.Keys.ToList();

        var results = new List<AvailableUpdate>();
        int completed = 0;
        int total = pfns.Count;
        int failed = 0;
        int listed = 0;
        int unlisted = 0;

        var batchList = pfns
            .Select((pfn, i) => (pfn, i))
            .GroupBy(x => x.i / LOOKUP_BATCH_SIZE)
            .Select(g => g.Select(x => x.pfn).ToList())
            .ToList();

        // Bounded channel (capacity 1): the producer stays at most one StoreEdgeFD fetch
        // ahead of the consumer, so the next batch's network call overlaps with the current
        // batch's DCAT lookup and concurrent version checks.
        var channel = Channel.CreateBounded<(List<string> Batch, Result<List<StoreEdgeFDProduct>> Result)>(1);

        // Producer: issues one StoreEdgeFD lookup per PFN batch and writes the result to
        // the channel. Runs concurrently with the consumer.
        var producer = Task.Run(
            async () =>
            {
                try
                {
                    foreach (var batch in batchList)
                    {
                        ct.ThrowIfCancellationRequested();

                        Result<List<StoreEdgeFDProduct>> batchResult;
                        try
                        {
                            batchResult = await LoadProducts(
                                    batch,
                                    market,
                                    language,
                                    ct
                                ).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            LogStoreLookupFailed(ex, batch.Count);
                            batchResult = Result<List<StoreEdgeFDProduct>>.Failure(ex);
                        }

                        await channel.Writer.WriteAsync((batch, batchResult), ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    channel.Writer.TryComplete();
                }
            },
            ct
        );

        // Consumer: reads each StoreEdgeFD result from the channel, performs a single DCAT
        // batch fetch for all packaged products, then does a soft version check (DCAT
        // AppVersion vs installed) — while the producer is already fetching the next batch.
        try
        {
            await foreach (var (batch, batchResult) in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                if (!batchResult.IsSuccess)
                {
                    foreach (var pfn in batch)
                        LogUnchecked(pfn, "the Store lookup failed");
                    failed += batch.Count;
                    completed += batch.Count;
                    progress?.Report((completed, total));
                    continue;
                }

                // Responses can omit families, duplicate products, or include other listings.
                // Match identities first so every requested family is counted exactly once.
                var requestedFamilies = batch.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var productsByPfn = batchResult.Value
                    .Where(product => product.PackageFamilyName is { } family && requestedFamilies.Contains(family))
                    .GroupBy(product => product.PackageFamilyName!, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

                // Batch-fetch DCAT packages for all packaged products in one request.
                var packagedIds = productsByPfn.Values
                    .Where(p => p.InstallerType == InstallerType.Packaged)
                    .Select(p => p.ProductId)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var dcatLookup = new Dictionary<string, IEnumerable<DCATPackage>>(
                    StringComparer.OrdinalIgnoreCase
                );
                if (packagedIds.Count > 0)
                {
                    try
                    {
                        var dcatResult =
                            await LoadPackages(
                                packagedIds,
                                market,
                                language,
                                ct
                            ).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        if (dcatResult.IsSuccess)
                        {
                            foreach (var dcatProduct in dcatResult.Value)
                                dcatLookup[dcatProduct.ProductId] = dcatProduct.Packages;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        LogDcatLookupFailed(ex, packagedIds.Count);
                    }
                }

                // Version checks are sequential to avoid overwhelming the FE3 endpoint.
                // Report progress by requested family, including missing Store results.
                foreach (var pfn in batch)
                {
                    ct.ThrowIfCancellationRequested();

                    var (verdict, update) = await CheckFamilyAsync(
                        installedByPfn[pfn], productsByPfn.GetValueOrDefault(pfn), dcatLookup, market, language, ct
                    ).ConfigureAwait(false);

                    if (verdict == FamilyVerdict.Unlisted)
                        unlisted++;
                    else
                        listed++;

                    if (verdict == FamilyVerdict.Unchecked)
                        failed++;

                    if (update is not null)
                        results.Add(update);

                    completed++;
                    progress?.Report((completed, total));
                }
            }
        }
        finally
        {
            // If the consumer exits early (e.g. cancellation), unblock any producer WriteAsync
            // and always observe the producer task to prevent unobserved exceptions.
            channel.Writer.TryComplete();
            try
            {
                await producer.ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                LogStoreLookupProducerFailed(ex);
            }
        }

        ct.ThrowIfCancellationRequested();

        // A Store that lists none of the installed apps gave no answer; that is a failed check, not
        // a device without Store apps.
        if (listed == 0 && unlisted > 0)
        {
            LogNothingListed(unlisted);
            failed += unlisted;
            unlisted = 0;
        }

        return new(results, failed, total - unlisted);
    }

    /// <summary>Decides one installed family from its Store listing and catalog packages, logging why it can't be checked.</summary>
    private async Task<(FamilyVerdict Verdict, AvailableUpdate? Update)> CheckFamilyAsync(
        InstalledPackage installed,
        StoreEdgeFDProduct? product,
        Dictionary<string, IEnumerable<DCATPackage>> catalogPackages,
        Market market,
        Lang language,
        CancellationToken ct
    )
    {
        var family = installed.PackageFamilyName;

        // Store-signed but not a Store product, such as the WinGet sources and Windows Security:
        // there is nothing to check, now or on a retry.
        if (product is null)
        {
            LogUnlisted(family);
            return (FamilyVerdict.Unlisted, null);
        }

        // Only a packaged listing with catalog packages can establish that this app is current.
        if (product.InstallerType != InstallerType.Packaged)
        {
            LogUnchecked(family, "the Store listing is not a packaged app");
            return (FamilyVerdict.Unchecked, null);
        }

        if (!catalogPackages.TryGetValue(product.ProductId, out var packages))
        {
            LogUnchecked(family, "the catalog returned no packages");
            return (FamilyVerdict.Unchecked, null);
        }

        var check = await _detector.CheckAsync(product.ProductId, installed, packages.ToList(), market, language, ct).ConfigureAwait(false);

        if (check.State == UpdateState.CheckFailed)
        {
            LogUnchecked(family, "no version could be read for this device");
            return (FamilyVerdict.Unchecked, null);
        }

        if (!check.HasUpdate)
            return (FamilyVerdict.Checked, null);

        return (FamilyVerdict.Checked, new AvailableUpdate(
            PackageFamilyName: family,
            ProductId: product.ProductId,
            Title: product.Title,
            LogoUrl: product.Logo?.Url,
            PublisherName: product.PublisherName,
            InstalledVersion: installed.Version.ToString(),
            StoreVersion: check.StoreVersion!,
            RevisionId: product.RevisionId,
            IsBundle: product.IsBundle,
            InstalledArchRid: installed.ArchRid,
            IsRegistrationPending: check.State == UpdateState.PendingRestart
        ));
    }

    /// <summary>What the check came to for one installed family.</summary>
    private enum FamilyVerdict
    {
        /// <summary>The Store has no listing for it; not a Store app.</summary>
        Unlisted,

        /// <summary>Listed, but no version could be established.</summary>
        Unchecked,

        Checked,
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Update check: Store lookup failed for a batch of {Count} apps")]
    private partial void LogStoreLookupFailed(Exception exception, int count);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Update check: DCAT lookup failed for {Count} products")]
    private partial void LogDcatLookupFailed(Exception exception, int count);

    [LoggerMessage(EventId = 3, Level = LogLevel.Error, Message = "Update check: Store lookup producer failed")]
    private partial void LogStoreLookupProducerFailed(Exception exception);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "Update check: couldn't check {PackageFamilyName}: {Reason}")]
    private partial void LogUnchecked(string packageFamilyName, string reason);

    [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "Update check: {PackageFamilyName} has no Store listing; skipped")]
    private partial void LogUnlisted(string packageFamilyName);

    [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "Update check: the Store listed none of the {Count} installed apps it was asked about")]
    private partial void LogNothingListed(int count);
}
