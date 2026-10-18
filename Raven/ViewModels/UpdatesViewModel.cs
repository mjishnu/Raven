using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Raven.Contracts.Services;
using Raven.Helpers;
using Raven.Models;
using Raven.Services;
using StoreListings.Library;

namespace Raven.ViewModels;

public partial class UpdatesViewModel : ObservableObject
{
    private readonly INavigationService _navigationService;
    private readonly ILocaleService _localeService;
    private readonly UpdateChecker _updateChecker;
    private readonly BatchUpdateService _batchUpdates;
    private readonly DownloadManagerService _downloads;
    private readonly ILogger<UpdatesViewModel> _logger;
    private readonly DotsAnimation _checkingDots = new();
    private readonly HashSet<DownloadItem> _observedDownloads = [];

    private readonly DispatcherQueue _dispatcher;

    [ObservableProperty]
    public partial ObservableCollection<UpdateItem> AvailableUpdates { get; set; } = [];

    [ObservableProperty]
    public partial ObservableCollection<UpdateItem> CompletedUpdates { get; set; } = [];

    [ObservableProperty]
    public partial ObservableCollection<DownloadItem> FailedUpdates { get; set; } = [];

    [ObservableProperty]
    public partial bool IsChecking { get; set; }

    [ObservableProperty]
    public partial bool IsUpdating { get; set; }

    [ObservableProperty]
    public partial int SelectedCount { get; set; }

    [ObservableProperty]
    public partial string CheckingProgressBase { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CheckingProgressDots { get; set; } = string.Empty;

    public bool HasUpdates => AvailableUpdates.Count > 0;
    public bool HasCompletedUpdates => CompletedUpdates.Count > 0;
    public bool HasFailedUpdates => FailedUpdates.Count > 0;
    public bool ShowUpdatesList => (HasUpdates || HasCompletedUpdates || HasFailedUpdates) && !IsChecking;
    public bool ShowEmptyState => !HasUpdates && !HasCompletedUpdates && !IsChecking && !IsUpdating;
    public bool IsAllSelected
    {
        get
        {
            var selectable = AvailableUpdates.Where(x => !x.IsProgressVisible).ToList();
            return selectable.Count > 0 && selectable.All(x => x.IsSelected);
        }
    }

    public string ButtonText =>
        IsChecking ? "Updates_ButtonChecking".GetLocalized()
        : SelectedCount > 0 ? "Updates_ButtonUpdate".GetLocalizedFormat(SelectedCount)
        : "Updates_ButtonCheck".GetLocalized();

    public bool ButtonEnabled => !IsChecking && (!IsUpdating || SelectedCount > 0);

    private CancellationTokenSource? _checkCts;
    private CancellationTokenSource? _updateCts;

    public UpdatesViewModel(
        INavigationService navigationService,
        ILocaleService localeService,
        UpdateChecker updateChecker,
        BatchUpdateService batchUpdates,
        DownloadManagerService downloads,
        DispatcherQueue dispatcher,
        ILogger<UpdatesViewModel> logger
    )
    {
        _navigationService = navigationService;
        _localeService = localeService;
        _updateChecker = updateChecker;
        _batchUpdates = batchUpdates;
        _downloads = downloads;
        _dispatcher = dispatcher;
        _logger = logger;

        AvailableUpdates.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasUpdates));
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(IsAllSelected));
            OnPropertyChanged(nameof(ShowUpdatesList));
        };

        CompletedUpdates.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasCompletedUpdates));
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(ShowUpdatesList));
        };

        FailedUpdates.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasFailedUpdates));
            OnPropertyChanged(nameof(ShowUpdatesList));
            OnPropertyChanged(nameof(ShowEmptyState));
        };

        _downloads.Downloads.CollectionChanged += OnDownloadsChanged;
        foreach (var download in _downloads.Downloads)
        {
            _observedDownloads.Add(download);
            download.PropertyChanged += OnDownloadItemPropertyChanged;
            if (download.LastInstallError != null && download.IsFromUpdateFlow)
                FailedUpdates.Add(download);
        }
    }

    private void OnDownloadsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // Moving a row changes its order, not membership or event subscriptions.
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move)
            return;
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        {
            foreach (var item in _observedDownloads)
                item.PropertyChanged -= OnDownloadItemPropertyChanged;
            _observedDownloads.Clear();
            FailedUpdates.Clear();
        }
        if (e.NewItems != null)
        {
            foreach (DownloadItem item in e.NewItems)
            {
                if (!_observedDownloads.Add(item))
                    continue;
                item.PropertyChanged += OnDownloadItemPropertyChanged;
                if (item.LastInstallError != null && item.IsFromUpdateFlow && !FailedUpdates.Contains(item))
                    _dispatcher.RunOnUIThread(() => FailedUpdates.Add(item));
            }
        }
        if (e.OldItems != null)
        {
            foreach (DownloadItem item in e.OldItems)
            {
                _observedDownloads.Remove(item);
                item.PropertyChanged -= OnDownloadItemPropertyChanged;
                _dispatcher.RunOnUIThread(() => FailedUpdates.Remove(item));
            }
        }
    }

    private void OnDownloadItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is DownloadItem item && e.PropertyName == nameof(DownloadItem.LastInstallError))
        {
            _dispatcher.RunOnUIThread(() =>
            {
                if (item.LastInstallError != null && item.IsFromUpdateFlow && !FailedUpdates.Contains(item))
                    FailedUpdates.Add(item);
                else if (item.LastInstallError == null)
                    FailedUpdates.Remove(item);
            });
        }
    }

    partial void OnIsCheckingChanged(bool value)
    {
        OnPropertyChanged(nameof(ButtonText));
        OnPropertyChanged(nameof(ButtonEnabled));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowUpdatesList));
    }

    partial void OnIsUpdatingChanged(bool value)
    {
        OnPropertyChanged(nameof(ButtonText));
        OnPropertyChanged(nameof(ButtonEnabled));
        OnPropertyChanged(nameof(ShowEmptyState));
    }

    partial void OnSelectedCountChanged(int value)
    {
        OnPropertyChanged(nameof(ButtonText));
        OnPropertyChanged(nameof(ButtonEnabled));
    }

    // Concurrent: while a batch runs, the button adds newly selected apps to it.
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task CheckForUpdatesOrUpdate()
    {
        if (SelectedCount > 0 && !IsChecking)
            await UpdateSelectedAsync();
        else if (!IsUpdating)
            await CheckForUpdatesAsync();
    }

    [RelayCommand]
    private void CancelCheck()
    {
        _checkCts?.Cancel();
    }

    [RelayCommand]
    private void ClearAllFailedUpdates()
    {
        foreach (var item in FailedUpdates.ToList())
            _downloads.SetLastError(item.ProductId, null);
    }

    [RelayCommand]
    private void ClearFailedUpdate(string productId) => _downloads.SetLastError(productId, null);

    [RelayCommand]
    private void CancelUpdate(string productId)
    {
        // Still queued: its job hasn't started, and any record is from an earlier download.
        if (_downloads.GetDownload(productId)?.IsActive != true
            && AvailableUpdates.FirstOrDefault(x => x.ProductId == productId) is { Status: DownloadStatus.Pending } queued)
        {
            _downloads.RequestCancellation(productId);
            queued.Status = DownloadStatus.Cancelling;
            return;
        }

        _downloads.CancelDownload(productId);
    }

    [RelayCommand]
    private void OpenUpdate(UpdateItem item) =>
        _navigationService.NavigateTo(
            typeof(AppViewModel).FullName!,
            new DownloadItem { ProductId = item.ProductId, InstallerType = InstallerType.Packaged, LogoUrl = item.LogoUrl }
        );

    [RelayCommand]
    private void OpenFailedUpdate(DownloadItem item) =>
        _navigationService.NavigateTo(typeof(AppViewModel).FullName!, item.ProductId);

    [RelayCommand]
    private void ToggleSelectAll()
    {
        bool allSelected = IsAllSelected;
        foreach (var item in AvailableUpdates.Where(x => !x.IsProgressVisible))
            item.IsSelected = !allSelected;
        RecalculateSelectedCount();
    }

    private async Task CheckForUpdatesAsync()
    {
        _logger.LogInformation("Checking for updates");

        foreach (var item in AvailableUpdates)
            item.PropertyChanged -= OnUpdateItemPropertyChanged;
        AvailableUpdates.Clear();

        // Hide the banner but keep the stored errors (the app page still offers them). Without
        // IsFromUpdateFlow, a later change to those errors doesn't bring them back here.
        foreach (var failedItem in FailedUpdates.ToList())
        {
            failedItem.IsFromUpdateFlow = false;
        }
        FailedUpdates.Clear();

        _checkCts?.Cancel();
        _checkCts?.Dispose();
        _checkCts = new CancellationTokenSource();
        IsChecking = true;

        CheckingProgressBase = "Updates_CheckingBase".GetLocalized();
        _checkingDots.Start(value => CheckingProgressDots = value);

        // The dots keep animating while the base text updates.
        var progress = new Progress<(int completed, int total)>(p =>
            CheckingProgressBase = "Updates_CheckingProgress".GetLocalizedFormat(p.completed, p.total));

        List<UpdateItem> updates = [];

        try
        {
            var available = await _updateChecker.CheckForUpdatesAsync(progress, _checkCts.Token, _localeService.Market, _localeService.Language);
            updates = available.Select(ToUpdateItem).ToList();
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Update check cancelled");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to check for updates");
        }

        _dispatcher.RunOnUIThread(() =>
        {
            _checkingDots.Stop();

            for (int i = 0; i < updates.Count; i++)
            {
                var item = updates[i];
                AvailableUpdates.Add(item);
                item.PropertyChanged += OnUpdateItemPropertyChanged;
            }

            IsChecking = false;
            CheckingProgressBase = string.Empty;
            CheckingProgressDots = string.Empty;
            RecalculateSelectedCount();
            OnPropertyChanged(nameof(HasUpdates));
            OnPropertyChanged(nameof(ShowEmptyState));
        });
    }

    private static UpdateItem ToUpdateItem(AvailableUpdate update) =>
        new()
        {
            PackageFamilyName = update.PackageFamilyName,
            ProductId = update.ProductId,
            Title = update.Title,
            LogoUrl = update.LogoUrl,
            PublisherName = update.PublisherName,
            InstalledVersion = update.InstalledVersion,
            StoreVersion = update.StoreVersion,
            RevisionId = update.RevisionId,
            IsBundle = update.IsBundle,
            InstalledArchRid = update.InstalledArchRid,
        };

    private async Task UpdateSelectedAsync()
    {
        // Only queue items that are not already being processed, here or by an app page job.
        var toUpdate = AvailableUpdates
            .Where(x => x.IsSelected && !x.IsProgressVisible && _downloads.GetDownload(x.ProductId)?.IsActive != true)
            .ToList();
        if (toUpdate.Count == 0)
            return;

        foreach (var updateItem in toUpdate)
            _downloads.SetLastError(updateItem.ProductId, null);

        bool freshStart = !IsUpdating;
        IsUpdating = true;

        if (freshStart)
        {
            _updateCts?.Cancel();
            _updateCts?.Dispose();
            _updateCts = new CancellationTokenSource();
        }
        else
        {
            // Reuse the existing CTS so new items join the current cancellation scope
            // without interrupting already-running downloads.
            _updateCts ??= new CancellationTokenSource();
        }

        try
        {
            await _batchUpdates.UpdateAppsAsync(
                toUpdate,
                _dispatcher,
                _updateCts.Token,
                OnUpdateItemCompleted,
                _localeService.Market,
                _localeService.Language
            );
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Batch update failed");
        }
        finally
        {
            // Reset any items stuck as Pending.
            foreach (var item in toUpdate.Where(x => x.Status == DownloadStatus.Pending))
            {
                item.Status = null;
                item.Progress = 0;
                item.StatusTextOverride = null;
                item.DisplayDetailsText = string.Empty;
                item.IsSelected = false;
            }

            RecalculateSelectedCount();

            // Clear the updating flag only once no items remain active.
            if (!AvailableUpdates.Any(x => x.IsProgressVisible))
            {
                IsUpdating = false;
                OnPropertyChanged(nameof(ShowEmptyState));
            }
        }
    }

    private void OnUpdateItemCompleted(UpdateItem item)
    {
        // Called on the UI thread via RunOnUIThread in ProcessItemAsync.
        if (item.Status == DownloadStatus.Completed)
        {
            item.PropertyChanged -= OnUpdateItemPropertyChanged;
            AvailableUpdates.Remove(item);
            CompletedUpdates.Insert(0, item);
        }
        else
        {
            // Cancelled or Failed: reset state and keep in the available list for retry.
            item.Status = null;
            item.Progress = 0;
            item.StatusTextOverride = null;
            item.DisplayDetailsText = string.Empty;
            item.IsSelected = false;
            RecalculateSelectedCount();
        }
    }

    private void OnUpdateItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(UpdateItem.IsSelected) &&
            e.PropertyName != nameof(UpdateItem.IsProgressVisible))
            return;

        // When an item transitions to a terminal non-progress state (Cancelled/Failed)
        // its checkbox re-enables before OnUpdateItemCompleted resets IsSelected.
        // Pre-emptively uncheck here so the checkbox never briefly shows
        // as enabled+checked, and so RecalculateSelectedCount below gets the right tally.
        if (sender is UpdateItem { IsSelected: true } item &&
            !item.IsProgressVisible &&
            item.Status is DownloadStatus.Cancelled or DownloadStatus.Failed)
        {
            item.IsSelected = false;
        }

        RecalculateSelectedCount();
    }

    private void RecalculateSelectedCount()
    {
        SelectedCount = AvailableUpdates.Count(x => x.IsSelected && !x.IsProgressVisible);
        OnPropertyChanged(nameof(IsAllSelected));
    }
}
