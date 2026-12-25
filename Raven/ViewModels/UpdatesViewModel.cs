using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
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
    private readonly HashSet<DownloadItem> _observedDownloads = [];

    private readonly IUiDispatcher _dispatcher;
    private readonly ILocalizer _localizer;

    public ObservableCollection<UpdateSection> Sections { get; } = [];

    public ObservableCollection<UpdateItem> AvailableUpdates { get; } = [];

    public ObservableCollection<UpdateItem> CompletedUpdates { get; } = [];

    public ObservableCollection<DownloadItem> FailedUpdates { get; } = [];

    [ObservableProperty]
    public partial bool IsChecking { get; set; }

    [ObservableProperty]
    public partial bool IsUpdating { get; set; }

    [ObservableProperty]
    public partial int SelectedCount { get; set; }

    [ObservableProperty]
    public partial string CheckingProgressBase { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int FailedCheckCount { get; set; }

    [ObservableProperty]
    public partial LoadError? CheckError { get; private set; }

    public bool ShowCheckWarning => FailedCheckCount > 0 && CheckError is null && !IsChecking;
    public string CheckWarningText => _localizer.Format("Updates_CheckWarning", FailedCheckCount);


    public bool ShowFailedBanner => HasFailedUpdates && !IsChecking;
    public bool ShowSelectableUpdates => HasUpdates && !IsChecking;
    public bool HasUpdates => AvailableUpdates.Count > 0;
    public bool HasCompletedUpdates => CompletedUpdates.Count > 0;
    public bool HasFailedUpdates => FailedUpdates.Count > 0;
    public bool ShowUpdatesList => (HasUpdates || HasCompletedUpdates || HasFailedUpdates) && !IsChecking && CheckError is null;
    public bool ShowEmptyState => !HasUpdates && !HasCompletedUpdates && !HasFailedUpdates && !IsChecking && !IsUpdating
        && FailedCheckCount == 0 && CheckError is null;
    public bool IsAllSelected
    {
        get
        {
            var selectable = AvailableUpdates.Where(x => !x.IsProgressVisible).ToList();
            return selectable.Count > 0 && selectable.All(x => x.IsSelected);
        }
    }

    public string ButtonText =>
        IsChecking ? _localizer.Get("Updates_ButtonChecking")
        : SelectedCount > 0 ? _localizer.Format("Updates_ButtonUpdate", SelectedCount)
        : _localizer.Get("Updates_ButtonCheck");

    public bool ButtonEnabled => !IsChecking && (!IsUpdating || SelectedCount > 0);

    private CancellationTokenSource? _checkCts;

    public UpdatesViewModel(
        INavigationService navigationService,
        ILocaleService localeService,
        UpdateChecker updateChecker,
        BatchUpdateService batchUpdates,
        DownloadManagerService downloads,
        IUiDispatcher dispatcher,
        ILogger<UpdatesViewModel> logger, ILocalizer localizer
    )
    {
        _navigationService = navigationService;
        _localeService = localeService;
        _updateChecker = updateChecker;
        _batchUpdates = batchUpdates;
        if (batchUpdates is not null)
            batchUpdates.SessionChanged += (_, _) => IsUpdating = batchUpdates.IsUpdating;
        _downloads = downloads;
        _dispatcher = dispatcher;
        _logger = logger;
        _localizer = localizer;
        Sections.Add(new(string.Empty));
        Sections.Add(new(string.Empty));
        Sections.Add(new(localizer.Get("UpdatesPage_Completed/Text")));

        AvailableUpdates.CollectionChanged += (_, _) =>
        {
            RecalculateSelectedCount();
            RefreshSections();
            OnPropertyChanged(nameof(HasUpdates));
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(IsAllSelected));
            OnPropertyChanged(nameof(ShowUpdatesList));
            OnPropertyChanged(nameof(ShowFailedBanner));
            OnPropertyChanged(nameof(ShowSelectableUpdates));
        };

        CompletedUpdates.CollectionChanged += (_, _) =>
        {
            RefreshSections();
            OnPropertyChanged(nameof(HasCompletedUpdates));
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(ShowUpdatesList));
            OnPropertyChanged(nameof(ShowFailedBanner));
            OnPropertyChanged(nameof(ShowSelectableUpdates));
        };

        FailedUpdates.CollectionChanged += (_, _) =>
        {
            RefreshSections();
            OnPropertyChanged(nameof(HasFailedUpdates));
            OnPropertyChanged(nameof(ShowUpdatesList));
            OnPropertyChanged(nameof(ShowFailedBanner));
            OnPropertyChanged(nameof(ShowSelectableUpdates));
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

    private void RefreshSections()
    {
        SyncRows(Sections[0], IsChecking ? [] :
            FailedUpdates.Select(item => new UpdateRow(null, item, false)).ToList());
        SyncRows(Sections[1], IsChecking ? [] :
            AvailableUpdates.Select(item => new UpdateRow(item, null, true)).ToList());
        SyncRows(Sections[2], IsChecking ? [] :
            CompletedUpdates.Select(item => new UpdateRow(item, null, false)).ToList());
    }

    private static void SyncRows(ObservableCollection<UpdateRow> rows, List<UpdateRow> desired)
    {
        for (var index = 0; index < desired.Count; index++)
        {
            if (index < rows.Count && rows[index] == desired[index]) continue;
            var existing = rows.IndexOf(desired[index]);
            if (existing >= 0) rows.Move(existing, index);
            else rows.Insert(index, desired[index]);
        }
        while (rows.Count > desired.Count) rows.RemoveAt(rows.Count - 1);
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
        NotifyCheckState();
        RefreshSections();
        OnPropertyChanged(nameof(ButtonText));
        OnPropertyChanged(nameof(ButtonEnabled));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowUpdatesList));
        OnPropertyChanged(nameof(ShowFailedBanner));
        OnPropertyChanged(nameof(ShowSelectableUpdates));
    }

    partial void OnFailedCheckCountChanged(int value) => NotifyCheckState();
    partial void OnCheckErrorChanged(LoadError? value) => NotifyCheckState();

    private void NotifyCheckState()
    {
        OnPropertyChanged(nameof(ShowCheckWarning));
        OnPropertyChanged(nameof(CheckWarningText));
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
    private void CancelUpdate(string productId) => _downloads.CancelDownload(productId);

    [RelayCommand]
    private void OpenUpdate(UpdateItem item) =>
        _navigationService.NavigateTo(
            PageKeys.App,
            new DownloadItem(_localizer) { ProductId = item.ProductId, InstallerType = InstallerType.Packaged, LogoUrl = item.LogoUrl }
        );

    [RelayCommand]
    private void OpenFailedUpdate(DownloadItem item) =>
        _navigationService.NavigateTo(PageKeys.App, item.ProductId);

    [RelayCommand]
    private void ToggleSelectAll()
    {
        bool allSelected = IsAllSelected;
        foreach (var item in AvailableUpdates.Where(x => !x.IsProgressVisible))
            item.IsSelected = !allSelected;
        RecalculateSelectedCount();
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (IsChecking || IsUpdating)
            return;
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
        FailedCheckCount = 0;
        CheckError = null;

        CheckingProgressBase = _localizer.Get("Updates_CheckingBase");

        // The dots keep animating while the base text updates.
        var progress = new Progress<(int completed, int total)>(p => _dispatcher.RunOnUIThread(() =>
        {
            if (IsChecking)
                CheckingProgressBase = _localizer.Format("Updates_CheckingProgress", p.completed, p.total);
        }));

        UpdateCheckResult? result = null;
        Exception? failure = null;

        try
        {
            result = await _updateChecker.CheckForUpdatesAsync(progress, _checkCts.Token, _localeService.Market, _localeService.Language);
        }
        catch (OperationCanceledException) when (_checkCts.IsCancellationRequested)
        {
            _logger.LogDebug("Update check cancelled");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to check for updates");
            failure = ex;
        }

        _dispatcher.RunOnUIThread(() =>
        {

            if (result is not null)
                ApplyCheckResult(result);
            else if (failure is not null)
                CheckError = ToCheckError(failure);

            IsChecking = false;
            CheckingProgressBase = string.Empty;
            RecalculateSelectedCount();
            RefreshSections();
            OnPropertyChanged(nameof(HasUpdates));
            OnPropertyChanged(nameof(ShowEmptyState));
        });
    }

    internal void ApplyCheckResult(UpdateCheckResult result)
    {
        FailedCheckCount = result.FailedCount;
        CheckError = result.TotalCount > 0 && result.FailedCount == result.TotalCount
            ? ToCheckError(result.LookupFailure)
            : null;
        foreach (var update in result.Updates)
        {
            var item = ToUpdateItem(update);
            if (item.Status == DownloadStatus.PendingRestart)
            {
                foreach (var previous in CompletedUpdates.Where(x => x.Status == DownloadStatus.PendingRestart
                    && string.Equals(x.ProductId, item.ProductId, StringComparison.OrdinalIgnoreCase)).ToList())
                    CompletedUpdates.Remove(previous);
                CompletedUpdates.Add(item);
            }
            else
            {
                AvailableUpdates.Add(item);
                item.PropertyChanged += OnUpdateItemPropertyChanged;
            }
        }
    }

    private LoadError ToCheckError(Exception? error) =>
        LoadError.From(error, _localizer, _localizer.Get("UpdatesPage_CheckError/Text"));

    private UpdateItem ToUpdateItem(AvailableUpdate update) =>
        new(_localizer)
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
            Status = update.IsRegistrationPending ? DownloadStatus.PendingRestart : null,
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

        try
        {
            await _batchUpdates.UpdateAppsAsync(
                toUpdate,
                CancellationToken.None,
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
            // Per-item completion owns row cleanup. These rows may already belong to a retry.
            _dispatcher.RunOnUIThread(RecalculateSelectedCount);
        }
    }

    private void OnUpdateItemCompleted(UpdateItem item)
    {
        // Called on the UI thread via RunOnUIThread in ProcessItemAsync.
        if (item.Status is DownloadStatus.Completed or DownloadStatus.PendingRestart)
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
