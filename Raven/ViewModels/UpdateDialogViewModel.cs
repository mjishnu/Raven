using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Services;

namespace Raven.ViewModels;

public enum UpdateDialogState { Checking, UpToDate, Available, Downloading, Error, Managed, UnsupportedLocation }

public sealed partial class UpdateDialogViewModel(
    IAppUpdater updater, IAppLifetime lifetime, BackgroundWork work, ILocalizer localizer, ISettingsStore settings,
    ILogger<UpdateDialogViewModel> logger) : ObservableObject, IDisposable
{
    private CancellationTokenSource? _operation;
    private GitHubReleaseInfo? _release;
    private string _error = string.Empty;
    private bool _cancelled;
    private bool _closed;
    private bool _preferenceLoaded;
    private bool _workRunning;
    private bool _showingPreference;
    private bool _savedCheckOnStartup = true;
    private int _preferenceRevision;
    private Task _preferenceSave = Task.CompletedTask;
    internal Task PendingPreferenceSave => _preferenceSave;
    public Task Completion { get; private set; } = Task.CompletedTask;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(Message), nameof(PrimaryText), nameof(CloseText),
        nameof(IsBusy), nameof(IsDownloading), nameof(IsIndeterminate), nameof(CanAct), nameof(ShowReleasePage),
        nameof(ShowWorkWarning))]
    [NotifyCanExecuteChangedFor(nameof(PrimaryActionCommand))]
    public partial UpdateDialogState State { get; private set; } = UpdateDialogState.UpToDate;

    /// <summary>The "check for updates on startup" choice, shown in the dialog while it is idle.</summary>
    [ObservableProperty]
    public partial bool CheckOnStartup { get; set; } = true;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasStartupPreferenceError))]
    public partial string? StartupPreferenceErrorMessage { get; private set; }

    public bool HasStartupPreferenceError => StartupPreferenceErrorMessage is not null;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ProgressText))]
    public partial int Progress { get; private set; }

    /// <summary>Updating exits Raven, so the offer warns that running downloads and updates will be cancelled.</summary>
    public bool ShowWorkWarning => _workRunning && State == UpdateDialogState.Available;
    public string WorkWarning => localizer.Get("BackgroundWork_StopContent");
    public bool ShowReleasePage => State is UpdateDialogState.Managed or UpdateDialogState.UnsupportedLocation;
    public bool IsBusy => State is UpdateDialogState.Checking or UpdateDialogState.Downloading;
    public bool IsDownloading => State == UpdateDialogState.Downloading;
    public bool IsIndeterminate => State == UpdateDialogState.Checking;
    public bool CanAct => !IsBusy;
    public string ProgressText => localizer.Format("Settings_UpdaterProgressPercent", Progress);
    public string PrimaryText => localizer.Get(State == UpdateDialogState.Available
        ? "Settings_UpdaterConfirmPrimary" : "Settings_AppUpdatesButton/Content");
    public string CloseText => localizer.Get(IsBusy ? "Settings_UpdaterDialogCancel" : "Settings_UpdaterDialogClose");
    public string Title => localizer.Get(State switch
    {
        UpdateDialogState.Checking => "Settings_UpdaterCheckingTitle",
        UpdateDialogState.Available => "Settings_UpdaterConfirmTitle",
        UpdateDialogState.Downloading => "Settings_UpdaterInstallingTitle",
        UpdateDialogState.Error => "Settings_UpdaterErrorTitle",
        UpdateDialogState.Managed or UpdateDialogState.UnsupportedLocation => "Settings_UpdaterConfirmTitle",
        _ => "Settings_UpdaterAlreadyLatestTitle",
    });
    public string Message => State switch
    {
        UpdateDialogState.Checking => localizer.Get("Settings_UpdaterCheckingContent"),
        UpdateDialogState.Available => localizer.Format("Settings_UpdaterConfirmContent", _release!.LatestVersion?.ToString() ?? _release.TagName),
        UpdateDialogState.Downloading => localizer.Get("Status_Installing"),
        UpdateDialogState.Error => localizer.Format("Settings_UpdaterErrorContent", _error),
        UpdateDialogState.Managed => localizer.Get("Settings_UpdaterWinGetContent"),
        UpdateDialogState.UnsupportedLocation => localizer.Get("Settings_UpdaterUnsupportedLocationContent"),
        _ => localizer.Get(_cancelled ? "Settings_UpdaterCheckCanceledContent" : "Settings_UpdaterAlreadyLatestContent"),
    };

    public async Task PrepareAsync(GitHubReleaseInfo? release = null)
    {
        _closed = false;
        _cancelled = false;
        _release = release;
        Progress = 0;
        // Read when the dialog opens; the warning doesn't follow work that starts or ends while it is open.
        _workRunning = work.IsBusy;
        OnPropertyChanged(nameof(ShowWorkWarning));
        if (release is null)
            Completion = CheckAsync();
        else
        {
            State = ReleaseState(release);
            OnPropertyChanged(nameof(Message));
            Completion = Task.CompletedTask;
        }
        // Loaded alongside the check, so the dialog opens straight into "Checking".
        await LoadStartupPreferenceAsync();
        await Completion;
    }

    private async Task LoadStartupPreferenceAsync()
    {
        await WaitForPreferenceSavesAsync();
        _preferenceLoaded = false;
        StartupPreferenceErrorMessage = null;
        try
        {
            _savedCheckOnStartup = await settings.GetAsync(RavenSettings.CheckForAppUpdatesOnStartup);
            CheckOnStartup = _savedCheckOnStartup;
        }
        catch (Exception error) { logger.LogError(error, "Failed to read startup update preference"); }
        _preferenceLoaded = true;
    }

    partial void OnCheckOnStartupChanged(bool value)
    {
        if (!_preferenceLoaded || _showingPreference)
            return;

        StartupPreferenceErrorMessage = null;
        _preferenceSave = SaveStartupPreferenceAsync(_preferenceSave, value, ++_preferenceRevision);
    }

    private async Task SaveStartupPreferenceAsync(Task previous, bool value, int revision)
    {
        await previous;
        try
        {
            await settings.SetAsync(RavenSettings.CheckForAppUpdatesOnStartup, value);
            _savedCheckOnStartup = value;
        }
        catch (Exception error)
        {
            logger.LogError(error, "Failed to save startup update preference");
            if (revision != _preferenceRevision)
                return;

            // Restore only the latest edit, without saving the rollback as another user choice.
            _showingPreference = true;
            try { CheckOnStartup = _savedCheckOnStartup; }
            finally { _showingPreference = false; }
            StartupPreferenceErrorMessage = localizer.Get("Settings_PreferenceSaveFailed");
        }
    }

    private async Task WaitForPreferenceSavesAsync()
    {
        Task saving;
        do
        {
            saving = _preferenceSave;
            await saving;
        }
        while (!ReferenceEquals(saving, _preferenceSave));
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private Task PrimaryActionAsync() => Completion = State == UpdateDialogState.Available ? DownloadAsync() : CheckAsync();

    private CancellationTokenSource BeginOperation()
    {
        _operation?.Dispose();
        _operation = new CancellationTokenSource();
        return _operation;
    }

    private async Task CheckAsync()
    {
        var operation = BeginOperation();
        _cancelled = false;
        _release = null;
        State = UpdateDialogState.Checking;
        try
        {
            var release = await updater.GetLatestAsync(operation.Token);
            if (_closed || operation.IsCancellationRequested) return;
            _release = release;
            State = ReleaseState(release);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            _cancelled = true;
            State = UpdateDialogState.UpToDate;
        }
        catch (Exception error) { ShowError(error); }
    }

    private async Task DownloadAsync()
    {
        var operation = BeginOperation();
        State = UpdateDialogState.Downloading;
        Progress = 0;
        var progress = new Progress<double>(value =>
        {
            if (!_closed && ReferenceEquals(_operation, operation) && State == UpdateDialogState.Downloading)
                Progress = Math.Clamp((int)Math.Round(value * 100), 0, 100);
        });
        try
        {
            // The updater starts waiting for Raven to exit as soon as it is launched.
            if (work.IsBusy)
            {
                await work.CancelAllAsync();
                operation.Token.ThrowIfCancellationRequested();
            }
            await updater.StartUpdateAsync(_release!, progress, operation.Token);
            await WaitForPreferenceSavesAsync();
            await lifetime.ExitAsync();
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            State = UpdateDialogState.Available;
        }
        catch (Exception error) { ShowError(error); }
    }

    private UpdateDialogState ReleaseState(GitHubReleaseInfo release) => release.IsUpToDate
        ? UpdateDialogState.UpToDate : updater.IsWinGetManaged ? UpdateDialogState.Managed
        : updater.IsUnsupportedLocation ? UpdateDialogState.UnsupportedLocation : UpdateDialogState.Available;

    private void ShowError(Exception error)
    {
        logger.LogError(error, "App update operation failed");
        _error = error.Message;
        _release = null;
        State = UpdateDialogState.Error;
        OnPropertyChanged(nameof(Message));
    }

    public void Cancel() => _operation?.Cancel();

    public async Task EndAsync()
    {
        _closed = true;
        Cancel();
        await Completion;
        await WaitForPreferenceSavesAsync();
        _operation?.Dispose();
        _operation = null;
    }

    public void Dispose()
    {
        Cancel();
        _operation?.Dispose();
    }
}
