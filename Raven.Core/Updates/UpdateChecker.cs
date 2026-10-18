using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Raven.Core.Packages;
using StoreListings.Library;

namespace Raven.Core.Updates;

/// <summary>
/// Finds updates for the installed Store-signed packaged apps: a cheap DCAT pre-filter, then an
/// FE3 confirmation, so only versions both services agree are newer get reported.
/// </summary>
public sealed partial class UpdateChecker
{
    private const int LOOKUP_BATCH_SIZE = 5;

    private readonly VersionCheckService _versionCheck;
    private readonly ILogger<UpdateChecker> _logger;

    public UpdateChecker(VersionCheckService versionCheck, ILogger<UpdateChecker> logger)
    {
        _versionCheck = versionCheck;
        _logger = logger;
    }

    public async Task<List<AvailableUpdate>> CheckForUpdatesAsync(
        IProgress<(int completed, int total)>? progress,
        CancellationToken ct,
        Market market = Market.US,
        Lang language = Lang.en
    )
    {
        var installedApps = PackagedAppDiscovery.GetAllInstalledStoreApps();

        var pfns = installedApps
            .Select(a => a.PackageFamilyName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var results = new List<AvailableUpdate>();
        int completed = 0;
        int total = pfns.Count;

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
                            batchResult = await StoreEdgeFDProduct.GetProductsByIdTypeAsync(
                                    batch,
                                    StoreIdType.PackageFamilyName,
                                    DeviceFamily.Desktop,
                                    market,
                                    language,
                                    ct
                                );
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

                        await channel.Writer.WriteAsync((batch, batchResult), ct);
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
            await foreach (var (batch, batchResult) in channel.Reader.ReadAllAsync(ct))
            {
                if (!batchResult.IsSuccess)
                {
                    completed += batch.Count;
                    progress?.Report((completed, total));
                    continue;
                }

                var products = batchResult.Value;

                // Batch-fetch DCAT packages for all packaged products in one request.
                var packagedIds = products
                    .Where(p => p.InstallerType == InstallerType.Packaged)
                    .Select(p => p.ProductId)
                    .ToList();

                var dcatLookup = new Dictionary<string, IEnumerable<StoreListings.Library.DCATPackage>>(
                    StringComparer.OrdinalIgnoreCase
                );
                if (packagedIds.Count > 0)
                {
                    try
                    {
                        var dcatResult =
                            await StoreListings.Library.DCATPackage.GetMultiplePackagesAsync(
                                packagedIds,
                                market,
                                language,
                                true,
                                ct
                            );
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
                // Per-product progress is reported as each check completes so the UI
                // stays responsive. Non-packaged products are counted inline.
                foreach (var product in products)
                {
                    ct.ThrowIfCancellationRequested();

                    if (product.InstallerType != InstallerType.Packaged)
                    {
                        completed++;
                        progress?.Report((completed, total));
                        continue;
                    }

                    // DCAT pre-filter then FE3 verification
                    // only show the update if both agree it's newer than the installed version.
                    string? storeVersion = null;
                    if (dcatLookup.TryGetValue(product.ProductId, out var pkgs))
                    {
                        storeVersion = pkgs
                            .Where(p => p.AppVersion.HasValue)
                            .OrderByDescending(p => p.AppVersion!.Value)
                            .FirstOrDefault()
                            ?.AppVersion
                            ?.ToString();
                    }

                    string? pfn = product.PackageFamilyName;
                    string? installedVersion = !string.IsNullOrWhiteSpace(pfn)
                        ? PackagedAppDiscovery.GetInstalledVersion(pfn)
                        : null;

                    if (VersionComparison.IsStoreNewer(storeVersion, installedVersion))
                    {
                        // Confirm the candidate against FE3 
                        var verifiedVersion = await _versionCheck.GetLatestVersionAsync(
                            product.ProductId,
                            InstallerType.Packaged,
                            ct,
                            prefetchedPackages: pkgs,
                            market: market,
                            language: language
                        );

                        if (VersionComparison.IsStoreNewer(verifiedVersion, installedVersion))
                        {
                            results.Add(
                                new AvailableUpdate(
                                    PackageFamilyName: pfn ?? string.Empty,
                                    ProductId: product.ProductId,
                                    Title: product.Title,
                                    LogoUrl: product.Logo?.Url,
                                    PublisherName: product.PublisherName,
                                    InstalledVersion: installedVersion ?? string.Empty,
                                    StoreVersion: verifiedVersion!,
                                    RevisionId: product.RevisionId,
                                    IsBundle: product.IsBundle
                                )
                            );
                        }
                    }

                    completed++;
                    progress?.Report((completed, total));
                }

                // Account for PFNs in the batch that returned no product.
                int unmatched = batch.Count - products.Count;
                if (unmatched > 0)
                {
                    completed += unmatched;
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
                await producer;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                LogStoreLookupProducerFailed(ex);
            }
        }

        return results;
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Update check: Store lookup failed for a batch of {Count} apps")]
    private partial void LogStoreLookupFailed(Exception exception, int count);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Update check: DCAT lookup failed for {Count} products")]
    private partial void LogDcatLookupFailed(Exception exception, int count);

    [LoggerMessage(EventId = 3, Level = LogLevel.Error, Message = "Update check: Store lookup producer failed")]
    private partial void LogStoreLookupProducerFailed(Exception exception);
}
