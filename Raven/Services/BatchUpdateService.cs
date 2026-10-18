using System.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Raven.Core.Jobs;
using Raven.Helpers;
using Raven.Models;
using StoreListings.Library;

namespace Raven.Services;

/// <summary>
/// Runs the Updates page's selected updates through <see cref="PackageJobRunner"/>, a few at a
/// time, mirroring each job's DownloadItem state onto its <see cref="UpdateItem"/>.
/// </summary>
public sealed class BatchUpdateService
{
    private const int MAX_CONCURRENT_UPDATES = 5;

    private readonly PackageJobRunner _runner;
    private readonly DownloadManagerService _downloads;
    private readonly ILogger<BatchUpdateService> _logger;

    public BatchUpdateService(PackageJobRunner runner, DownloadManagerService downloads, ILogger<BatchUpdateService> logger)
    {
        _runner = runner;
        _downloads = downloads;
        _logger = logger;
    }

    public async Task UpdateAppsAsync(
        IReadOnlyList<UpdateItem> items,
        DispatcherQueue dispatcher,
        CancellationToken ct,
        Action<UpdateItem> onItemCompleted,
        Market market,
        Lang language
    )
    {
        var queue = items.ToList();

        // Mark all items as Pending up front
        foreach (var item in queue)
        {
            if (!_downloads.IsCancellationRequested(item.ProductId))
                dispatcher.RunOnUIThread(() => item.Status = DownloadStatus.Pending);
        }

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = MAX_CONCURRENT_UPDATES,
            CancellationToken = ct,
        };

        await Parallel.ForEachAsync(queue, parallelOptions, async (item, token) =>
        {
            await ProcessItemAsync(item, dispatcher, token, onItemCompleted, market, language).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private async Task ProcessItemAsync(
        UpdateItem item,
        DispatcherQueue dispatcher,
        CancellationToken ct,
        Action<UpdateItem> onItemCompleted,
        Market market,
        Lang language
    )
    {
        try
        {
            await RunUpdateAsync(item, dispatcher, ct, market, language).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A fault in one item's bookkeeping must not cancel the rest of the batch.
            _logger.LogError(ex, "Update failed | ProductId={ProductId}", item.ProductId);
            dispatcher.RunOnUIThread(() => item.Status = DownloadStatus.Failed);
        }

        // Enqueue the completion callback on the UI thread so that item.Status is guaranteed
        // to be current — all prior RunOnUIThread status updates are FIFO-queued before this one.
        dispatcher.RunOnUIThread(() => onItemCompleted(item));
    }

    private async Task RunUpdateAsync(
        UpdateItem item,
        DispatcherQueue dispatcher,
        CancellationToken ct,
        Market market,
        Lang language
    )
    {
        var productData = new ProductData
        {
            ProductId = item.ProductId,
            Title = item.Title,
            Description = string.Empty,
            PublisherName = item.PublisherName,
            Logo = new Image(item.LogoUrl ?? string.Empty, "Transparent", 0, 0),
            Screenshots = [],
            Rating = 0,
            RatingCount = 0,
            InstallerType = InstallerType.Packaged,
            RevisionId = item.RevisionId,
            PackageFamilyName = item.PackageFamilyName,
            IsBundle = item.IsBundle,
        };

        var downloadItem = _downloads.AddDownload(productData);
        downloadItem.IsFromUpdateFlow = true;

        var unsubscribeDownloadItem = SubscribeToDownloadItem(item, downloadItem, dispatcher);

        using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        try
        {
            // Registering first means a cancel clicked before this item started cancels the token
            // right away, so the runner ends it as Cancelled without showing Pending.
            _downloads.RegisterCancellationToken(item.ProductId, itemCts);

            var result = await _runner
                .RunAsync(
                    new PackageJobRequest(
                        item.ProductId, InstallerType.Packaged, market, language,
                        ArchRid: item.InstalledArchRid, Title: item.Title, PackageFamilyName: item.PackageFamilyName),
                    new DownloadItemJobReporter(_downloads, downloadItem, dispatcher),
                    itemCts.Token
                )
                .ConfigureAwait(false);

            if (result.Unexpected)
                _logger.LogError(result.Error, "Update failed | ProductId={ProductId}", item.ProductId);

            // Set the outcome directly as well: mirroring misses it when the download record was
            // removed while the job ran (an install still completes after its record is deleted).
            var status = result.Outcome switch
            {
                PackageJobOutcome.Completed => DownloadStatus.Completed,
                PackageJobOutcome.Cancelled => DownloadStatus.Cancelled,
                _ => DownloadStatus.Failed,
            };
            dispatcher.RunOnUIThread(() => item.Status = status);
        }
        finally
        {
            _downloads.UnregisterCancellationToken(item.ProductId);
            // Keep mirroring until the reporter's queued terminal status has been applied.
            dispatcher.RunOnUIThread(unsubscribeDownloadItem);
        }
    }

    private static Action SubscribeToDownloadItem(UpdateItem updateItem, DownloadItem downloadItem, DispatcherQueue dispatcher)
    {
        PropertyChangedEventHandler handler = (sender, e) =>
        {
            if (sender is not DownloadItem di)
                return;

            switch (e.PropertyName)
            {
                case nameof(DownloadItem.Status):
                    dispatcher.RunOnUIThread(() => updateItem.Status = di.Status);
                    break;
                case nameof(DownloadItem.Progress):
                    dispatcher.RunOnUIThread(() => updateItem.Progress = di.Progress);
                    break;
                case nameof(DownloadItem.StatusTextOverride):
                    dispatcher.RunOnUIThread(() => updateItem.StatusTextOverride = di.StatusTextOverride);
                    break;
                case nameof(DownloadItem.DisplayDetailsText):
                    dispatcher.RunOnUIThread(() => updateItem.DisplayDetailsText = di.DisplayDetailsText);
                    break;
            }
        };

        downloadItem.PropertyChanged += handler;
        return () => downloadItem.PropertyChanged -= handler;
    }
}
