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
    private readonly Func<CancellationToken, Task<IAsyncDisposable>> _acquireLease;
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
        : this(runner, downloads, logger, dispatcher, sessionLock.AcquireAsync)
    {
    }

    internal BatchUpdateService(PackageJobRunner runner, DownloadManagerService downloads, ILogger<BatchUpdateService> logger, IUiDispatcher dispatcher,
        Func<CancellationToken, Task<IAsyncDisposable>> acquireLease)
    {
        _runner = runner;
        _dispatcher = dispatcher;
        _acquireLease = acquireLease;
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
        Task<IAsyncDisposable> lease;
        lock (_sessionGate)
        {
            if (_batchCount++ == 0)
            {
                _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                try { _lease = _acquireLease(_sessionCts.Token); }
                catch (Exception error) { _lease = Task.FromException<IAsyncDisposable>(error); }
            }
            session = _sessionCts!;
            lease = _lease!;
        }
        NotifySessionChanged();
        try
        {
            var jobs = new List<Task>();
            foreach (var item in items)
            {
                var itemCts = CancellationTokenSource.CreateLinkedTokenSource(session.Token, ct);
                var request = new PackageJobRequest(item.ProductId, InstallerType.Packaged, market, language,
                    ArchRid: item.InstalledArchRid, Title: item.Title, PackageFamilyName: item.PackageFamilyName);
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
                jobs.Add(ProcessItemAsync(item, download, request, itemCts, lease,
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
                    _lease = null;
                    end = true;
                }
            }
            try
            {
                if (end)
                {
                    try
                    {
                        await session.CancelAsync().ConfigureAwait(false);
                        try { await using var held = await lease.ConfigureAwait(false); }
                        catch (OperationCanceledException) when (session.IsCancellationRequested) { }
                    }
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
        _slots.Dispose();
    }

    private async Task ProcessItemAsync(
        UpdateItem item,
        DownloadItem download,
        PackageJobRequest request,
        CancellationTokenSource itemCts,
        Task<IAsyncDisposable> lease,
        Action unsubscribe,
        Action<UpdateItem> onItemCompleted
    )
    {
        var reporter = new DownloadItemJobReporter(_downloads, download, _dispatcher);
        bool entered = false;
        try
        {
            await lease.WaitAsync(itemCts.Token).ConfigureAwait(false);
            await _slots.WaitAsync(itemCts.Token).ConfigureAwait(false);
            entered = true;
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
            if (entered) _slots.Release();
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
