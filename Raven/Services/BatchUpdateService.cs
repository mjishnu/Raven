using System.ComponentModel;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Core.Jobs;
using Raven.Helpers;
using Raven.Models;
using StoreListings.Library;

namespace Raven.Services;

/// <summary>
/// Runs the Updates page's selected updates through <see cref="PackageJobRunner"/>, a few at a
/// time, mirroring each job's DownloadItem state onto its <see cref="UpdateItem"/>.
/// </summary>
public sealed partial class BatchUpdateService : IDisposable
{
    private const int MAX_CONCURRENT_UPDATES = 5;

    private readonly Lock _sessionGate = new();
    private readonly SemaphoreSlim _slots = new(MAX_CONCURRENT_UPDATES);
    private readonly UpdateSessionLock _sessionLock;
    private readonly IUiDispatcher _dispatcher;
    private CancellationTokenSource? _sessionCts;
    private Task<IAsyncDisposable>? _lease;
    private int _batchCount;
    public bool IsUpdating { get { lock (_sessionGate) return _batchCount > 0; } }
    public event EventHandler? SessionChanged;

    private readonly PackageJobRunner _runner;
    private readonly DownloadManagerService _downloads;
    private readonly ILogger<BatchUpdateService> _logger;

    public BatchUpdateService(PackageJobRunner runner, DownloadManagerService downloads, ILogger<BatchUpdateService> logger, IUiDispatcher dispatcher, UpdateSessionLock sessionLock)
    {
        _runner = runner;
        _dispatcher = dispatcher;
        _sessionLock = sessionLock;
        _downloads = downloads;
        _logger = logger;
    }

    public async Task UpdateAppsAsync(
        IReadOnlyList<UpdateItem> items,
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
                _dispatcher.RunOnUIThread(() => item.Status = DownloadStatus.Pending);
        }

        CancellationTokenSource session;
        Task<IAsyncDisposable> lease;
        lock (_sessionGate)
        {
            if (_batchCount++ == 0)
            {
                _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _lease = _sessionLock.AcquireAsync(_sessionCts.Token);
            }
            session = _sessionCts!;
            lease = _lease!;
        }
        NotifySessionChanged();
        try
        {
            await lease.ConfigureAwait(false);
            await Task.Run(async () => await Task.WhenAll(queue.Select(async item =>
            {
                await _slots.WaitAsync(session.Token).ConfigureAwait(false);
                try { await ProcessItemAsync(item, session.Token, onItemCompleted, market, language).ConfigureAwait(false); }
                finally { _slots.Release(); }
            })).ConfigureAwait(false), session.Token).ConfigureAwait(false);
        }
        finally
        {
            var end = false;
            lock (_sessionGate)
            {
                if (--_batchCount == 0)
                {
                    _sessionCts = null;
                    _lease = null;
                    end = true;
                }
            }
            if (end)
            {
                if (lease.IsCompletedSuccessfully)
                    await lease.Result.DisposeAsync().ConfigureAwait(false);
                session.Dispose();
            }
            NotifySessionChanged();
        }
    }

    private void NotifySessionChanged() => _dispatcher.RunOnUIThread(() => SessionChanged?.Invoke(this, EventArgs.Empty));

    public void Dispose()
    {
        lock (_sessionGate) _sessionCts?.Cancel();
        _slots.Dispose();
    }

    private async Task ProcessItemAsync(
        UpdateItem item,
        CancellationToken ct,
        Action<UpdateItem> onItemCompleted,
        Market market,
        Lang language
    )
    {
        try
        {
            await RunUpdateAsync(item, ct, market, language).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A fault in one item's bookkeeping must not cancel the rest of the batch.
            _logger.LogError(ex, "Update failed | ProductId={ProductId}", item.ProductId);
            _dispatcher.RunOnUIThread(() => item.Status = DownloadStatus.Failed);
        }

        // Enqueue the completion callback on the UI thread so that item.Status is guaranteed
        // to be current — all prior RunOnUIThread status updates are FIFO-queued before this one.
        _dispatcher.RunOnUIThread(() => onItemCompleted(item));
    }

    private async Task RunUpdateAsync(
        UpdateItem item,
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

        Action unsubscribeDownloadItem = () => { };
        _dispatcher.RunOnUIThread(() => unsubscribeDownloadItem = SubscribeToDownloadItem(item, downloadItem));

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
                    new DownloadItemJobReporter(_downloads, downloadItem, _dispatcher),
                    itemCts.Token
                )
                .ConfigureAwait(false);

            if (result.Unexpected)
                _logger.LogError(result.Error, "Update failed | ProductId={ProductId}", item.ProductId);

            // Set the outcome directly as well: mirroring misses it when the download record was
            // removed while the job ran (an install still completes after its record is deleted).
            var status = result.Outcome switch
            {
                PackageJobOutcome.Completed when result.IsRegistrationDeferred => DownloadStatus.PendingRestart,
                PackageJobOutcome.Completed => DownloadStatus.Completed,
                PackageJobOutcome.Cancelled => DownloadStatus.Cancelled,
                _ => DownloadStatus.Failed,
            };
            _dispatcher.RunOnUIThread(() => item.Status = status);
        }
        finally
        {
            _downloads.UnregisterCancellationToken(item.ProductId);
            // Keep mirroring until the reporter's queued terminal status has been applied.
            _dispatcher.RunOnUIThread(() => unsubscribeDownloadItem());
        }
    }

    private static Action SubscribeToDownloadItem(UpdateItem updateItem, DownloadItem downloadItem)
    {
        updateItem.Job = downloadItem;
        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName == nameof(DownloadItem.Status))
                updateItem.Status = downloadItem.Status;
        };
        downloadItem.PropertyChanged += handler;
        return () =>
        {
            downloadItem.PropertyChanged -= handler;
            updateItem.Progress = downloadItem.Progress;
            updateItem.Job = null;
        };
    }
}
