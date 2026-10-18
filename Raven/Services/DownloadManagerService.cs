using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using Microsoft.Extensions.Options;
using Microsoft.UI.Dispatching;
using Raven.Core.Persistence;
using Raven.Helpers;
using Raven.Models;
using StoreListings.Library;

namespace Raven.Services;

public class DownloadManagerService : IDownloadRecordStore
{
    private readonly DispatcherQueue _dispatcher;
    private readonly IPersistentListStore<DownloadItem> _fileStore;
    private readonly object _lock = new();
    // Register records immediately: background jobs can read them before the UI inserts their rows.
    private readonly Dictionary<string, DownloadItem> _items = [];
    private readonly ObservableCollection<DownloadItem> _downloads = [];
    private readonly Task _loadTask;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancellationTokens = new();
    private readonly ConcurrentDictionary<string, bool> _cancellationRequested = new();
    // Set when Downloads.json couldn't be read: saving the partial in-memory list would replace the
    // user's file, so this session doesn't save it.
    private volatile bool _loadFailed;

    public DownloadManagerService(
        DispatcherQueue dispatcher,
        IPersistentListStore<DownloadItem> fileStore,
        IOptions<PackageDownloaderOptions> downloaderOptions)
    {
        _dispatcher = dispatcher;
        _fileStore = fileStore;
        DownloadsRootFolder = downloaderOptions.Value.DownloadsRoot;
        // No UI observers exist until EnsureLoaded returns. Keep startup file I/O off the UI thread.
        _loadTask = Task.Run(async () =>
        {
            try
            {
                await LoadDownloadsAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _loadFailed = true;
                Debug.WriteLine($"Error loading downloads: {ex.Message}");
            }
        });
    }

    public ObservableCollection<DownloadItem> Downloads
    {
        get { EnsureLoaded(); return _downloads; }
    }

    private void EnsureLoaded() => _loadTask.GetAwaiter().GetResult();

    /// <summary>The folder that holds one download folder per app.</summary>
    public string DownloadsRootFolder { get; }

    public DownloadItem? GetDownload(string productId)
    {
        EnsureLoaded();
        lock (_lock)
            return _items.GetValueOrDefault(productId);
    }

    public DownloadItem AddDownload(ProductData productInfo) =>
        Add(new DownloadItem
        {
            ProductId = productInfo.ProductId,
            Title = productInfo.Title,
            LogoUrl = productInfo.Logo?.Url,
            PublisherName = productInfo.PublisherName,
            RevisionId = productInfo.RevisionId,
            InstallerType = productInfo.InstallerType,
            PackageFamilyName = productInfo.PackageFamilyName,
            Status = DownloadStatus.Downloading,
            LastAccessedAt = DateTime.Now,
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
            Flush();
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
        item.LastAccessedAt = DateTime.Now;
        if (status is DownloadStatus.Completed or DownloadStatus.Cancelled or DownloadStatus.Failed or DownloadStatus.Cancelling)
            item.StatusTextOverride = null;
        if (status == DownloadStatus.Completed)
            item.Progress = 100;
        if (status is DownloadStatus.Completed or DownloadStatus.Cancelled or DownloadStatus.Failed)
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
        Flush();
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
            Flush();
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
            Flush();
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
            Flush();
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
        var item = Add(new DownloadItem
        {
            ProductId = productId,
            Title = title,
            InstallerType = installerType,
            PackageFamilyName = packageFamilyName,
            Status = DownloadStatus.Downloading,
            LastAccessedAt = DateTime.Now,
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
            Flush();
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
        var items = await _fileStore.LoadAsync().ConfigureAwait(false);
        foreach (var item in items.OrderByDescending(d => d.LastAccessedAt))
        {
            // Keep the most recent record of a product; a malformed duplicate must not abort the load,
            // or the next save would write back only the records read so far.
            if (string.IsNullOrEmpty(item.ProductId) || !_items.TryAdd(item.ProductId, item))
                continue;
            if (item.IsActive)
                item.Status = DownloadStatus.Cancelled;
            _downloads.Add(item);
        }
    }

    private async Task SaveDownloadsAsync()
    {
        if (_loadFailed)
            return;

        List<DownloadItem> snapshot;
        lock (_lock)
            snapshot = _items.Values.ToList();
        await _fileStore.SaveAsync(snapshot).ConfigureAwait(false);
    }

    private readonly object _saveGate = new();
    private Task _saveTask = Task.CompletedTask;
    private System.Threading.Timer? _debounceTimer;

    public void Flush() => SaveDownloadsThrottled(force: true);

    private void SaveDownloadsThrottled(bool force = false)
    {
        lock (_saveGate)
        {
            _debounceTimer ??= new System.Threading.Timer(
                _ => FlushPendingSave(), null, Timeout.Infinite, Timeout.Infinite);
            _debounceTimer.Change(force ? 0 : 1500, Timeout.Infinite);
        }
    }

    private void FlushPendingSave()
    {
        lock (_saveGate)
        {
            // Never write concurrently, even if a save takes longer than the debounce interval.
            _saveTask = _saveTask.ContinueWith(
                _ => SaveDownloadsAsync(), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        }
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
        Flush();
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
        Flush();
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
            Debug.WriteLine($"Error deleting downloads root folder: {ex.Message}");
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
                        Debug.WriteLine($"Error deleting file {file.Path}: {ex.Message}");
                    }
                }
            }

            var root = DownloadsRootFolder;
            if (Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any())
                Directory.Delete(root);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Error deleting files for {item.ProductId}: {ex.Message}");
        }
    }

    /// <summary>Core reports typed download failures in English; persist and show them localized.</summary>
    private static Exception? LocalizeError(Exception? error) =>
        error is PackageDownloadException pde
            ? new PackageDownloadException(
                pde.Failure,
                pde.Failure switch
                {
                    PackageDownloadFailure.Stalled => "Download_Status_Stalled".GetLocalized(),
                    PackageDownloadFailure.MissingPackage => "Download_Status_MissingPackage".GetLocalized(),
                    PackageDownloadFailure.HashMismatch => "Download_Status_HashMismatch".GetLocalized(),
                    _ => pde.Message,
                }
            )
            : error;
}
