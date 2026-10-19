using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Raven.Contracts.Services;
using Raven.Core.Persistence;
using Raven.Helpers;
using Raven.Models;
using StoreListings.Library;

namespace Raven.Services;

public sealed partial class DownloadManagerService : IDownloadRecordStore, IDisposable
{
    private readonly IUiDispatcher _dispatcher;
    private readonly ILocalizer _localizer;
    private readonly IPersistentListStore<DownloadRecord> _fileStore;
    private readonly Lock _lock = new();
    // Register records immediately: background jobs can read them before the UI inserts their rows.
    private readonly Dictionary<string, DownloadItem> _items = [];
    private readonly ObservableCollection<DownloadItem> _downloads = [];
    private Task? _loadTask;
    private readonly ILogger<DownloadManagerService> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancellationTokens = new();
    private readonly ConcurrentDictionary<string, bool> _cancellationRequested = new();
    // Set when Downloads.json couldn't be read: saving the partial in-memory list would replace the
    // user's file, so this session doesn't save it.
    private volatile bool _loadFailed;

    public DownloadManagerService(
        IUiDispatcher dispatcher,
        IPersistentListStore<DownloadRecord> fileStore,
        IOptions<PackageDownloaderOptions> downloaderOptions,
        ILogger<DownloadManagerService> logger, TimeProvider timeProvider, ILocalizer localizer)
    {
        _dispatcher = dispatcher;
        _localizer = localizer;
        _fileStore = fileStore;
        DownloadsRootFolder = downloaderOptions.Value.DownloadsRoot;
        _logger = logger;
        _timeProvider = timeProvider;
    }

    public Task InitializeAsync() => _loadTask ??= LoadSafelyAsync();

    private async Task LoadSafelyAsync()
    {
        try { await LoadDownloadsAsync(); }
        catch (Exception error)
        {
            _loadFailed = true;
            _logger.LogError(error, "Failed to load downloads; saving is disabled for this session");
        }
    }

    public ObservableCollection<DownloadItem> Downloads
    {
        get { EnsureLoaded(); return _downloads; }
    }

    private void EnsureLoaded()
    {
        if (!InitializeAsync().IsCompletedSuccessfully)
            throw new InvalidOperationException("Await InitializeAsync before accessing downloads.");
    }

    /// <summary>The folder that holds one download folder per app.</summary>
    public string DownloadsRootFolder { get; }

    public DownloadItem? GetDownload(string productId)
    {
        EnsureLoaded();
        lock (_lock)
            return _items.GetValueOrDefault(productId);
    }

    public DownloadItem AddDownload(ProductData productInfo) =>
        Add(new DownloadItem(_localizer)
        {
            ProductId = productInfo.ProductId,
            Title = productInfo.Title,
            LogoUrl = productInfo.Logo?.Url,
            PublisherName = productInfo.PublisherName,
            RevisionId = productInfo.RevisionId,
            InstallerType = productInfo.InstallerType,
            PackageFamilyName = productInfo.PackageFamilyName,
            Status = DownloadStatus.Downloading,
            LastAccessedAt = _timeProvider.GetUtcNow().UtcDateTime,
            ProductInfo = productInfo,
        });

    /// <summary>Registers the item now and inserts its row on the UI thread; an existing record wins.</summary>
    private DownloadItem Add(DownloadItem newItem)
    {
        EnsureLoaded();
        DownloadItem item;
        lock (_lock)
        {
            if (_items.TryGetValue(newItem.ProductId, out var existing))
                return existing;

            item = newItem;
            _items.Add(item.ProductId, item);
        }

        _dispatcher.RunOnUIThread(() =>
        {
            lock (_lock)
            {
                if (!ReferenceEquals(_items.GetValueOrDefault(item.ProductId), item))
                    return;
                _downloads.Insert(ActiveSlot(item), item);
            }
            SaveDownloadsThrottled(force: true);
        });
        return item;
    }

    // Called on the UI thread while holding _lock, for both new rows and reactivated rows.
    private int ActiveSlot(DownloadItem item)
    {
        int slot = 0;
        foreach (var other in _downloads)
        {
            if (ReferenceEquals(other, item))
                continue;
            if (!other.IsActive || string.Compare(other.Title, item.Title, StringComparison.OrdinalIgnoreCase) > 0)
                break;
            slot++;
        }
        return slot;
    }

    public void SetStatus(DownloadItem item, DownloadStatus status) => _dispatcher.RunOnUIThread(() =>
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_items.GetValueOrDefault(item.ProductId), item))
                return;
        }
        bool wasActive = item.IsActive;
        item.LastAccessedAt = _timeProvider.GetUtcNow().UtcDateTime;
        if (status is DownloadStatus.PendingRestart or DownloadStatus.Completed or DownloadStatus.Cancelled or DownloadStatus.Failed or DownloadStatus.Cancelling)
            item.IsResolving = false;
        if (status is DownloadStatus.Completed or DownloadStatus.PendingRestart)
            item.Progress = 100;
        if (status is DownloadStatus.PendingRestart or DownloadStatus.Completed or DownloadStatus.Cancelled or DownloadStatus.Failed)
            _cancellationRequested.TryRemove(item.ProductId, out _);

        item.Status = status;
        lock (_lock)
        {
            int index = _downloads.IndexOf(item);
            if (index >= 0)
            {
                // Every inactive status update is a use; keep the inactive section most recent first.
                int target = item.IsActive
                    ? (wasActive ? index : ActiveSlot(item))
                    : _downloads.Count(d => d.IsActive);
                if (index != target)
                    _downloads.Move(index, target);
            }
        }
        // Persist the applied status, including when the caller was a background job.
        SaveDownloadsThrottled(force: true);
    });

    public void SetStoreVersion(DownloadItem item, string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return;
        _dispatcher.RunOnUIThread(() =>
        {
            if (string.Equals(item.StoreVersion, version, StringComparison.OrdinalIgnoreCase))
                return;
            item.StoreVersion = version;
            SaveDownloadsThrottled(force: true);
        });
    }

    public void SetRevision(DownloadItem item, string? revisionId)
    {
        if (string.IsNullOrWhiteSpace(revisionId))
            return;
        _dispatcher.RunOnUIThread(() =>
        {
            if (string.Equals(item.RevisionId, revisionId, StringComparison.OrdinalIgnoreCase))
                return;
            item.RevisionId = revisionId;
            SaveDownloadsThrottled(force: true);
        });
    }


    public void SetLastError(string productId, Exception? error)
    {
        var localized = LocalizeError(error);
        _dispatcher.RunOnUIThread(() =>
        {
            if (GetDownload(productId) is not { } item)
                return;
            item.LastInstallError = localized;
            SaveDownloadsThrottled(force: true);
        });
    }

    public void RegisterCancellationToken(string productId, CancellationTokenSource cts)
    {
        // Publish first so a concurrent cancel sees either this token or the remembered request.
        _cancellationTokens[productId] = cts;
        if (_cancellationRequested.TryRemove(productId, out var requested) && requested)
            TryCancel(cts);
    }

    public void UnregisterCancellationToken(string productId)
    {
        _cancellationTokens.TryRemove(productId, out _);
        _cancellationRequested.TryRemove(productId, out _);
    }

    public void CancelDownload(string productId) => _dispatcher.RunOnUIThread(() =>
    {
        var item = GetDownload(productId);
        if (item?.Status == DownloadStatus.Completed)
            return;

        if (item?.Status != DownloadStatus.Installing)
        {
            _cancellationRequested[productId] = true;
            if (item is not null)
                SetStatus(item, DownloadStatus.Cancelling);
        }

        // Cancelling must be applied first: Cancel can synchronously finish the job as Cancelled.
        // During installation, the runner decides the final outcome from what was actually installed.
        if (_cancellationTokens.TryGetValue(productId, out var cts))
            TryCancel(cts);
    });

    /// <summary>
    /// Cancels a job that may not have started yet (a queued update). Unlike <see cref="CancelDownload"/>,
    /// it leaves the product's record from an earlier job as it is; the job ends as Cancelled as soon
    /// as it registers its token.
    /// </summary>
    public void RequestCancellation(string productId)
    {
        _cancellationRequested[productId] = true;
        if (_cancellationTokens.TryGetValue(productId, out var cts))
            TryCancel(cts);
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { } // The job can dispose it between lookup and cancellation.
    }

    public bool IsCancellationRequested(string productId) =>
        (_cancellationTokens.TryGetValue(productId, out var cts) && cts.IsCancellationRequested)
        || _cancellationRequested.ContainsKey(productId);

    // ── IDownloadRecordStore ─────────────────────────────────────
    // File entries are plain metadata, not observable UI state. Keep writes synchronous under
    // _lock so the pipeline can immediately read a newly recorded file/hash on a background thread.

    public DownloadRecordSnapshot EnsureRecord(string productId, string title, InstallerType installerType, string? packageFamilyName)
    {
        var item = Add(new DownloadItem(_localizer)
        {
            ProductId = productId,
            Title = title,
            InstallerType = installerType,
            PackageFamilyName = packageFamilyName,
            Status = DownloadStatus.Downloading,
            LastAccessedAt = _timeProvider.GetUtcNow().UtcDateTime,
        });

        lock (_lock)
        {
            return new DownloadRecordSnapshot(
                item.ProductId, item.Title, item.InstallerType, item.PackageFamilyName,
                item.DownloadedFiles.Select(f => new DownloadedFileInfo(f.Path, f.Hash, f.IsMainPackage)).ToList()
            );
        }
    }

    public string? GetFileHash(string productId, string filePath)
    {
        EnsureLoaded();
        lock (_lock)
            return _items.GetValueOrDefault(productId)?.DownloadedFiles.FirstOrDefault(
                f => string.Equals(f.Path, filePath, StringComparison.OrdinalIgnoreCase))?.Hash;
    }

    public void DownloadStarted(string productId, string downloadPath, IReadOnlySet<string> expectedPaths)
    {
        EnsureLoaded();
        int removed;
        lock (_lock)
            removed = _items.GetValueOrDefault(productId)?.DownloadedFiles.RemoveAll(f => !expectedPaths.Contains(f.Path)) ?? 0;
        if (removed > 0)
            SaveDownloadsThrottled();

        _dispatcher.RunOnUIThread(() =>
        {
            if (GetDownload(productId) is not { } item || item.DownloadPath == downloadPath)
                return;
            item.DownloadPath = downloadPath;
            SaveDownloadsThrottled(force: true);
        });
    }

    public void ForgetFile(string productId, string filePath)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var removed = _items.GetValueOrDefault(productId)?.DownloadedFiles.RemoveAll(
                f => string.Equals(f.Path, filePath, StringComparison.OrdinalIgnoreCase)) ?? 0;
            if (removed == 0)
                return;
        }
        SaveDownloadsThrottled();
    }

    public void FileVerified(string productId, string filePath, string? hash, bool isMainPackage)
    {
        EnsureLoaded();
        lock (_lock)
        {
            if (!_items.TryGetValue(productId, out var item))
                return;
            var existing = item.DownloadedFiles.FirstOrDefault(
                f => string.Equals(f.Path, filePath, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
                item.DownloadedFiles.Add(new() { Path = filePath, Hash = hash, IsMainPackage = isMainPackage });
            else
            {
                existing.IsMainPackage = isMainPackage;
                existing.Hash = hash;
            }
        }
        SaveDownloadsThrottled();
    }

    // Runs before the guarded getters expose the collection; never wait on _loadTask here.
    private async Task LoadDownloadsAsync()
    {
        var items = await _fileStore.LoadAsync();
        foreach (var record in items.OrderByDescending(d => d.LastAccessedAt))
        {
            var item = DownloadItem.FromRecord(record, _localizer);
            item.LastAccessedAt = item.LastAccessedAt.ToUniversalTime();
            // Keep the most recent record of a product; a malformed duplicate must not abort the load,
            // or the next save would write back only the records read so far.
            if (string.IsNullOrEmpty(item.ProductId) || !_items.TryAdd(item.ProductId, item))
                continue;
            if (item.IsActive)
                item.Status = DownloadStatus.Cancelled;
            _downloads.Add(item);
        }
    }

    private readonly Lock _saveGate = new();
    private Task _saveTask = Task.CompletedTask;
    private System.Threading.Timer? _debounceTimer;

    public async Task FlushAsync()
    {
        await InitializeAsync().ConfigureAwait(false);
        Task save;
        lock (_saveGate)
        {
            _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            save = QueueSnapshotSave();
        }
        await save.ConfigureAwait(false);
    }

    private void SaveDownloadsThrottled(bool force = false)
    {
        lock (_saveGate)
        {
            _debounceTimer ??= new System.Threading.Timer(_ =>
            {
                lock (_saveGate)
                    _ = QueueSnapshotSave().RunAndLog(_logger, "Save downloads");
            }, null, Timeout.Infinite, Timeout.Infinite);
            _debounceTimer.Change(force ? 0 : 1500, Timeout.Infinite);
        }
    }

    private Task QueueSnapshotSave()
    {
        if (_loadFailed)
            return _saveTask;
        List<DownloadRecord> snapshot;
        lock (_lock)
            snapshot = _items.Values.Select(item => item.ToRecord()).ToList();
        return _saveTask = SaveAfterAsync(_saveTask, snapshot);
    }

    private async Task SaveAfterAsync(Task previous, List<DownloadRecord> snapshot)
    {
        try { await previous.ConfigureAwait(false); }
        catch (Exception error) { _logger.LogError(error, "Previous downloads save failed; retrying latest snapshot"); }
        await _fileStore.SaveAsync(snapshot).ConfigureAwait(false);
    }

    public void RemoveDownload(string productId, bool deleteFiles = true) => _dispatcher.RunOnUIThread(() =>
    {
        if (GetDownload(productId) is not { } item)
            return;
        if (item.IsActive)
            CancelDownload(productId);
        if (deleteFiles)
            DeleteDownloadedFiles(item);

        lock (_lock)
        {
            _items.Remove(productId);
            _downloads.Remove(item);
        }
        SaveDownloadsThrottled(force: true);
    });

    public void ResetAllDownloads(bool deleteFiles = true) => _dispatcher.RunOnUIThread(() =>
    {
        EnsureLoaded();
        List<DownloadItem> snapshot;
        lock (_lock)
            snapshot = _items.Values.ToList();
        foreach (var item in snapshot)
        {
            if (item.IsActive)
                CancelDownload(item.ProductId);
            if (deleteFiles)
                DeleteDownloadedFiles(item);
        }

        lock (_lock)
        {
            _items.Clear();
            _downloads.Clear();
        }
        _cancellationTokens.Clear();
        // Unregistered jobs still need to consume the cancellation remembered by CancelDownload.
        if (deleteFiles)
            DeleteDownloadsRootFolder();
        SaveDownloadsThrottled(force: true);
    });

    private void DeleteDownloadsRootFolder()
    {
        try
        {
            var root = DownloadsRootFolder;
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete downloads root");
        }
    }

    private void DeleteDownloadedFiles(DownloadItem item)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(item.DownloadPath) && Directory.Exists(item.DownloadPath))
                Directory.Delete(item.DownloadPath, recursive: true);
            else
            {
                foreach (var file in item.DownloadedFiles)
                {
                    try
                    {
                        if (File.Exists(file.Path))
                            File.Delete(file.Path);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to delete downloaded file {FilePath}", file.Path);
                    }
                }
            }

            var root = DownloadsRootFolder;
            if (Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any())
                Directory.Delete(root);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete downloads for {ProductId}", item.ProductId);
        }
    }

    /// <summary>Core reports typed download failures in English; persist and show them localized.</summary>
    public void Dispose() => _debounceTimer?.Dispose();

    private Exception? LocalizeError(Exception? error) =>
        error is PackageDownloadException pde
            ? new PackageDownloadException(
                pde.Failure,
                pde.Failure switch
                {
                    PackageDownloadFailure.Stalled => _localizer.Get("Download_Status_Stalled"),
                    PackageDownloadFailure.MissingPackage => _localizer.Get("Download_Status_MissingPackage"),
                    PackageDownloadFailure.HashMismatch => _localizer.Get("Download_Status_HashMismatch"),
                    _ => pde.Message,
                }
            )
            : error;
}
