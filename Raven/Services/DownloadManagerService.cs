using System.Collections.ObjectModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Raven.Contracts.Services;
using Raven.Core.Persistence;
using Raven.Core.Jobs;
using Raven.Helpers;
using Raven.Models;
using StoreListings.Library;

namespace Raven.Services;

public enum ResetDownloadsResult { Reset, Busy, Failed }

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
    private readonly Dictionary<string, CancellationTokenSource> _claims = [];
    // Set under _lock through Reset cleanup, preference writes and restart handoff.
    private bool _resetting;
    private int _localInstalls;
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

        InsertRow(item);
        return item;
    }

    private void InsertRow(DownloadItem item) => _dispatcher.RunOnUIThread(() =>
        {
            lock (_lock)
            {
                if (!ReferenceEquals(_items.GetValueOrDefault(item.ProductId), item))
                    return;
                _downloads.Insert(ActiveSlot(item), item);
            }
            SaveDownloadsThrottled(force: true);
        });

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
            if ((_items.TryGetValue(item.ProductId, out var current) && !ReferenceEquals(current, item))
                || (status == DownloadStatus.Cancelling && item.Status == DownloadStatus.Installing))
                return;
        }
        bool wasActive = item.IsActive;
        item.LastAccessedAt = _timeProvider.GetUtcNow().UtcDateTime;
        if (status is DownloadStatus.PendingRestart or DownloadStatus.Completed or DownloadStatus.Cancelled or DownloadStatus.Failed or DownloadStatus.Cancelling)
            item.IsResolving = false;
        if (status is DownloadStatus.Completed or DownloadStatus.PendingRestart)
            item.Progress = 100;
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

    /// <summary>
    /// Shows the rows of a handed-over pass's remaining apps as waiting rather than cancelled, until the
    /// resumed pass takes them over. Call on the UI thread after <see cref="InitializeAsync"/>; nothing
    /// is saved, since the resumed jobs save their own state.
    /// </summary>
    public void MarkResuming(IReadOnlyCollection<string> productIds)
    {
        EnsureLoaded();
        lock (_lock)
        {
            foreach (var productId in productIds)
            {
                if (!_items.TryGetValue(productId, out var item) || item.IsActive)
                    continue;
                item.Status = DownloadStatus.Pending;
                _downloads.Move(_downloads.IndexOf(item), ActiveSlot(item));
            }
        }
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


    public void SetLastError(string productId, Exception? error, PackageJobStage stage = PackageJobStage.Install)
    {
        var localized = LocalizeError(error);
        _dispatcher.RunOnUIThread(() =>
        {
            if (GetDownload(productId) is not { } item)
                return;
            item.PersistedError = localized is null ? null : InstallFailureInfo.FromException(localized, stage);
            SaveDownloadsThrottled(force: true);
        });
    }

    /// <summary>
    /// Owns a product from queue time; the token source is the job's claim identity.
    /// Returns null when another job owns the product or Reset is deleting downloads.
    /// </summary>
    public DownloadItem? TryBeginJob(PackageJobRequest request, CancellationTokenSource cts,
        bool isFromUpdateFlow = false, ProductData? product = null)
    {
        EnsureLoaded();
        DownloadItem item;
        bool added;
        lock (_lock)
        {
            if (_resetting || !_claims.TryAdd(request.ProductId, cts))
                return null;
            added = !_items.TryGetValue(request.ProductId, out item!);
            if (added)
            {
                item = new DownloadItem(_localizer)
                {
                    ProductId = request.ProductId, Title = request.Title ?? request.ProductId,
                    InstallerType = request.InstallerType, PackageFamilyName = request.PackageFamilyName,
                    ProductInfo = product, LogoUrl = product?.Logo?.Url,
                    PublisherName = product?.PublisherName ?? string.Empty,
                };
                _items.Add(item.ProductId, item);
            }
            item.WasDownloadOnly = request.DownloadOnly;
            item.VersionTarget = request.VersionTarget;
            item.IsFromUpdateFlow = isFromUpdateFlow;
            item.IgnoreDependencyFilter = request.IgnoreDependencyFilter;
            item.InstallDependenciesSeparately = request.Install.InstallDependenciesSeparately;
        }
        ActiveJobsChanged?.Invoke(this, EventArgs.Empty);
        if (added) InsertRow(item);
        _dispatcher.RunOnUIThread(() =>
            {
                item.LastInstallError = null;
                item.Progress = 0;
                SetStatus(item, DownloadStatus.Pending);
            });
        return item;
    }

    /// <summary>
    /// Claimed jobs, queued or running: what <see cref="CancelAll"/> stops. Local installs don't count; a
    /// failed one keeps its claim through its error dialog.
    /// </summary>
    public int ActiveJobCount
    {
        get { lock (_lock) return _claims.Count; }
    }

    /// <summary>Raised, outside the lock, whenever <see cref="ActiveJobCount"/> changes.</summary>
    public event EventHandler? ActiveJobsChanged;

    /// <summary>Protects local deployment, including retry prompts, from Reset's restart.</summary>
    public IDisposable? TryBeginLocalInstall()
    {
        lock (_lock)
        {
            if (_resetting)
                return null;
            _localInstalls++;
        }
        return new LocalInstallClaim(this);
    }

    private sealed partial class LocalInstallClaim(DownloadManagerService owner) : IDisposable
    {
        private DownloadManagerService? _owner = owner;
        public void Dispose()
        {
            var current = Interlocked.Exchange(ref _owner, null);
            if (current is null)
                return;
            lock (current._lock) current._localInstalls--;
        }
    }

    public void EndJob(string productId, CancellationTokenSource cts)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_claims.GetValueOrDefault(productId), cts))
                return;
            _claims.Remove(productId);
        }
        ActiveJobsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Cancels every claimed job, as if each were cancelled from Downloads.</summary>
    public void CancelAll()
    {
        List<string> claimed;
        lock (_lock)
            claimed = [.. _claims.Keys];
        foreach (var productId in claimed)
            CancelDownload(productId);
    }

    public void CancelDownload(string productId) => _dispatcher.RunOnUIThread(() =>
    {
        var item = GetDownload(productId);
        CancellationTokenSource? cts;
        lock (_lock) cts = _claims.GetValueOrDefault(productId);
        if (cts is null)
            return;
        if (item is not null)
            SetStatus(item, DownloadStatus.Cancelling);

        // Cancelling must be applied first: Cancel can synchronously finish the job as Cancelled.
        // During installation, the runner decides the final outcome from what was actually installed.
        TryCancel(cts);
    });

    private static void TryCancel(CancellationTokenSource cts)
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { } // The job can dispose it between lookup and cancellation.
    }

    // â”€â”€ IDownloadRecordStore â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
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
        foreach (var record in items.Where(record => record is not null).OrderByDescending(d => d.LastAccessedAt))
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

    /// <param name="keepIfClaimed">Leave the download alone when a job owns the product by the time
    /// the removal runs, instead of cancelling that job.</param>
    public void RemoveDownload(string productId, bool keepIfClaimed = false) => _dispatcher.RunOnUIThread(() =>
    {
        if (GetDownload(productId) is not { } item)
            return;
        if (keepIfClaimed)
            lock (_lock)
                if (_claims.ContainsKey(productId))
                    return;
        CancelDownload(productId);
        if (!DeleteDownloadedFiles(item))
            return;

        lock (_lock)
        {
            _items.Remove(productId);
            _downloads.Remove(item);
        }
        SaveDownloadsThrottled(force: true);
    });

    /// <summary>
    /// Deletes every download and its record. Call on the UI thread. Refused while any job holds a
    /// claim or local installation: a cancelled job can still have its files open. New activity is
    /// refused until cleanup and the optional preference/restart continuation finish.
    /// A record whose files couldn't be deleted is kept, so the user can retry.
    /// </summary>
    public async Task<ResetDownloadsResult> ResetAllDownloadsAsync(Func<Task>? afterCleanup = null)
    {
        EnsureLoaded();
        List<DownloadItem> snapshot;
        lock (_lock)
        {
            if (_loadFailed)
                return ResetDownloadsResult.Failed;
            if (_resetting || _claims.Count > 0 || _localInstalls > 0)
                return ResetDownloadsResult.Busy;
            _resetting = true;
            snapshot = _items.Values.ToList();
        }
        try
        {
            var deleted = snapshot.Where(DeleteDownloadedFiles).ToList();
            lock (_lock)
            {
                foreach (var item in deleted)
                {
                    _items.Remove(item.ProductId);
                    _downloads.Remove(item);
                }
            }
            var cleaned = deleted.Count == snapshot.Count && DeleteDownloadsRootFolder();
            try { await FlushAsync(); }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save downloads after reset");
                return ResetDownloadsResult.Failed;
            }
            if (!cleaned)
                return ResetDownloadsResult.Failed;
            if (afterCleanup is not null)
                await afterCleanup();
            return ResetDownloadsResult.Reset;
        }
        finally
        {
            lock (_lock) _resetting = false;
        }
    }

    private bool DeleteDownloadsRootFolder()
    {
        try
        {
            var root = DownloadsRootFolder;
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete downloads root");
            return false;
        }
    }

    /// <returns>False when any of the item's files remain.</returns>
    private bool DeleteDownloadedFiles(DownloadItem item)
    {
        try
        {
            var deleted = true;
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
                        deleted = false;
                        _logger.LogWarning(ex, "Failed to delete downloaded file {FilePath}", file.Path);
                    }
                }
            }

            var root = DownloadsRootFolder;
            if (Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any())
                Directory.Delete(root);
            return deleted;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete downloads for {ProductId}", item.ProductId);
            return false;
        }
    }

    public void Dispose() => _debounceTimer?.Dispose();

    /// <summary>Core reports typed download failures in English; persist and show them localized.</summary>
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
