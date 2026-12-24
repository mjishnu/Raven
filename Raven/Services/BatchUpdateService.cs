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
/// time through the shared <see cref="JobSlots"/>, mirroring each job's DownloadItem state onto
/// its <see cref="UpdateItem"/>.
/// </summary>
public sealed partial class BatchUpdateService : IDisposable
{
    private readonly Lock _sessionGate = new();
    private readonly JobSlots _slots;
    private readonly IUiDispatcher _dispatcher;
    private CancellationTokenSource? _sessionCts;
    private int _batchCount;
    public bool IsUpdating { get { lock (_sessionGate) return _batchCount > 0; } }
    public event EventHandler? SessionChanged;

    private readonly PackageJobRunner _runner;
    private readonly DownloadManagerService _downloads;
    private readonly ILogger<BatchUpdateService> _logger;

    public BatchUpdateService(PackageJobRunner runner, DownloadManagerService downloads, ILogger<BatchUpdateService> logger, IUiDispatcher dispatcher, JobSlots slots)
    {
        _runner = runner;
        _dispatcher = dispatcher;
        _slots = slots;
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
        CancellationTokenSource session;
        lock (_sessionGate)
        {
            if (_batchCount++ == 0)
                _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            session = _sessionCts!;
        }
        NotifySessionChanged();
        try
        {
            var jobs = new List<Task>();
            foreach (var item in items)
            {
                var itemCts = CancellationTokenSource.CreateLinkedTokenSource(session.Token, ct);
                var request = new PackageJobRequest(item.ProductId, InstallerType.Packaged, market, language,
                    ArchRid: item.InstalledArchRid, Title: item.Title, PackageFamilyName: item.PackageFamilyName,
                    FreshStoreData: true);
                var download = _downloads.TryBeginJob(request, itemCts, isFromUpdateFlow: true);
                if (download is null)
                {
                    itemCts.Dispose();
                    _dispatcher.RunOnUIThread(() => item.IsSelected = false);
                    continue;
                }
                _downloads.SetRevision(download, item.RevisionId);
                var attempt = new object();
                item.BatchAttempt = attempt;
                Action unsubscribe = () => { };
                _dispatcher.RunOnUIThread(() =>
                {
                    if (!ReferenceEquals(item.BatchAttempt, attempt)) return;
                    download.LogoUrl = item.LogoUrl;
                    download.PublisherName = item.PublisherName;
                    unsubscribe = SubscribeToDownloadItem(item, download, attempt);
                });
                jobs.Add(ProcessItemAsync(item, download, request, itemCts,
                    () => unsubscribe(), completed =>
                    {
                        if (ReferenceEquals(completed.BatchAttempt, attempt))
                            onItemCompleted(completed);
                    }));
            }
            await Task.WhenAll(jobs).ConfigureAwait(false);
        }
        finally
        {
            var end = false;
            lock (_sessionGate)
            {
                if (--_batchCount == 0)
                {
                    _sessionCts = null;
                    end = true;
                }
            }
            try
            {
                if (end)
                {
                    try { await session.CancelAsync().ConfigureAwait(false); }
                    finally { session.Dispose(); }
                }
            }
            finally { NotifySessionChanged(); }
        }
    }

    private void NotifySessionChanged() => _dispatcher.RunOnUIThread(() => SessionChanged?.Invoke(this, EventArgs.Empty));

    public void Dispose()
    {
        lock (_sessionGate) _sessionCts?.Cancel();
    }

    private async Task ProcessItemAsync(
        UpdateItem item,
        DownloadItem download,
        PackageJobRequest request,
        CancellationTokenSource itemCts,
        Action unsubscribe,
        Action<UpdateItem> onItemCompleted
    )
    {
        var reporter = new DownloadItemJobReporter(_downloads, download, _dispatcher);
        IDisposable? slot = null;
        try
        {
            slot = await _slots.EnterAsync(itemCts.Token).ConfigureAwait(false);
            var result = await Task.Run(() => _runner.RunAsync(request, reporter, itemCts.Token)).ConfigureAwait(false);
            if (result.Unexpected)
                _logger.LogError(result.Error, "Update failed | ProductId={ProductId}", item.ProductId);
        }
        catch (OperationCanceledException) when (itemCts.IsCancellationRequested)
        {
            reporter.Finished(new(PackageJobOutcome.Cancelled, PackageJobStage.Resolve));
        }
        catch (Exception ex)
        {
            // A fault in one item's bookkeeping must not cancel the rest of the batch.
            _logger.LogError(ex, "Update failed | ProductId={ProductId}", item.ProductId);
            reporter.Finished(new(PackageJobOutcome.Failed, PackageJobStage.Resolve, Error: ex, Unexpected: true));
        }
        finally
        {
            slot?.Dispose();
            _downloads.EndJob(item.ProductId, itemCts);
            itemCts.Dispose();
            _dispatcher.RunOnUIThread(() => { unsubscribe(); onItemCompleted(item); });
        }
    }

    private static Action SubscribeToDownloadItem(UpdateItem updateItem, DownloadItem downloadItem, object attempt)
    {
        updateItem.Job = downloadItem;
        updateItem.Status = downloadItem.Status;
        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (ReferenceEquals(updateItem.BatchAttempt, attempt) && args.PropertyName == nameof(DownloadItem.Status))
                updateItem.Status = downloadItem.Status;
        };
        downloadItem.PropertyChanged += handler;
        return () =>
        {
            downloadItem.PropertyChanged -= handler;
            if (!ReferenceEquals(updateItem.BatchAttempt, attempt)) return;
            updateItem.Progress = downloadItem.Progress;
            updateItem.Job = null;
        };
    }
}
