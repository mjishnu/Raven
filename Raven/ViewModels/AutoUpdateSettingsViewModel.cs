using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Core.AutoUpdate;
using Raven.Core.Packages;
using Raven.Core.Persistence;
using Raven.Models;
using Raven.Services;

namespace Raven.ViewModels;

/// <summary>
/// The Automatic updates section. Each preference is saved as soon as it changes; when that fails
/// (the scheduled task couldn't be registered, or the file couldn't be written) the section shows
/// the saved values again, with an error. The app list and the run history are read on each load.
/// </summary>
public sealed partial class AutoUpdateSettingsViewModel : ObservableObject
{
    private static readonly AutoUpdateInterval[] Intervals =
        [AutoUpdateInterval.TwelveHours, AutoUpdateInterval.Daily, AutoUpdateInterval.Weekly, AutoUpdateInterval.Monthly];

    private readonly AutoUpdateService _autoUpdate;
    private readonly IInstalledPackages _installed;
    private readonly Func<IPersistentListStore<AutoUpdateRunSummary>> _historyFactory;
    private readonly ILocalizer _localizer;
    private readonly ILogger<AutoUpdateSettingsViewModel> _logger;
    private bool _showing;
    private int _saveRevision;
    private bool _resetting;

    public AutoUpdateSettingsViewModel(
        AutoUpdateService autoUpdate,
        IInstalledPackages installed,
        Func<IPersistentListStore<AutoUpdateRunSummary>> historyFactory,
        ILocalizer localizer,
        ILogger<AutoUpdateSettingsViewModel> logger)
    {
        _autoUpdate = autoUpdate;
        _installed = installed;
        _historyFactory = historyFactory;
        _localizer = localizer;
        _logger = logger;
        // Matches Intervals; the legacy six-hour enum value is not offered.
        IntervalNames =
        [
            localizer.Get("AutoUpdate_IntervalTwelveHours"),
            localizer.Get("AutoUpdate_IntervalDaily"),
            localizer.Get("AutoUpdate_IntervalWeekly"),
            localizer.Get("AutoUpdate_IntervalMonthly"),
        ];
        Show(autoUpdate.Current);
    }

    public event EventHandler? PreferencesChanged;

    public bool CanEditPreferences => !_resetting;

    internal void SetResetting(bool resetting)
    {
        if (SetProperty(ref _resetting, resetting, nameof(CanEditPreferences)))
            Show(_autoUpdate.Current);
    }

    public void Refresh()
    {
        ++_saveRevision;
        ErrorMessage = null;
        Show(_autoUpdate.Current);
    }

    public bool IsAppEnabled(string packageFamilyName) =>
        _autoUpdate.Current.Enabled && !_autoUpdate.Current.IsExcluded(packageFamilyName);

    public Task SetAppEnabledAsync(string packageFamilyName, bool enabled) =>
        StartSave(settings => enabled && !settings.Enabled
            ? settings with
            {
                Enabled = true,
                IncludedPackageFamilies = (string[])[packageFamilyName],
                ExcludedPackageFamilies = [],
            }
            : settings.WithAppIncluded(packageFamilyName, enabled));

    public List<string> IntervalNames { get; }

    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    [ObservableProperty]
    public partial int SelectedIntervalIndex { get; set; }

    [ObservableProperty]
    public partial bool SkipOnMeteredConnection { get; set; }

    [ObservableProperty]
    public partial bool SkipOnBatterySaver { get; set; }

    [ObservableProperty]
    public partial bool DeleteAfterUpdate { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorMessage { get; private set; }

    public bool HasError => ErrorMessage is not null;

    [ObservableProperty]
    public partial string AppSearchQuery { get; set; } = string.Empty;

    public ObservableCollection<AutoUpdateAppItem> Apps { get; } = [];

    public ObservableCollection<AutoUpdateAppItem> FilteredApps { get; } = [];

    /// <summary>Newest first.</summary>
    public ObservableCollection<AutoUpdateRunRow> History { get; } = [];

    public string LastRunText => History.Count == 0
        ? _localizer.Get("Settings_AutoUpdateNeverRun")
        : _localizer.Format("Settings_AutoUpdateLastRun", History[0].When, History[0].Result);

    public string AppsHeader => _localizer.Format("Settings_AutoUpdateAppsHeader", Apps.Count(app => app.IsIncluded), Apps.Count);

    /// <summary>The latest save; loading waits for it before showing the saved preferences.</summary>
    internal Task PendingSave { get; private set; } = Task.CompletedTask;

    partial void OnIsEnabledChanged(bool value) => Save(s => s with { Enabled = value });

    partial void OnSelectedIntervalIndexChanged(int value)
    {
        if (value >= 0 && value < Intervals.Length)
            Save(s => s with { Interval = Intervals[value] });
    }

    partial void OnSkipOnMeteredConnectionChanged(bool value) => Save(s => s with { SkipOnMeteredConnection = value });

    partial void OnSkipOnBatterySaverChanged(bool value) => Save(s => s with { SkipOnBatterySaver = value });

    partial void OnDeleteAfterUpdateChanged(bool value) => Save(s => s with { DeleteAfterUpdate = value });

    partial void OnAppSearchQueryChanged(string value) => ApplyAppFilter();

    [RelayCommand]
    private async Task LoadAsync()
    {
        Task pendingSave;
        do
        {
            pendingSave = PendingSave;
            await pendingSave;
        }
        while (!ReferenceEquals(pendingSave, PendingSave));
        Show(_autoUpdate.Current);

        IReadOnlyList<InstalledPackage> installed = [];
        List<AutoUpdateRunSummary> runs = [];
        try
        {
            installed = await _installed.GetStoreAppsAsync();
        }
        catch (Exception error)
        {
            _logger.LogError(error, "Failed to list the installed apps for automatic updates");
        }

        try
        {
            runs = await _historyFactory().LoadAsync();
        }
        catch (Exception error)
        {
            _logger.LogError(error, "Failed to read the automatic update history");
        }

        Apps.Clear();
        foreach (var package in installed.OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            var app = new AutoUpdateAppItem(package.DisplayName, package.PackageFamilyName, !_autoUpdate.Current.IsExcluded(package.PackageFamilyName));
            app.PropertyChanged += OnAppPropertyChanged;
            Apps.Add(app);
        }
        ApplyAppFilter();

        History.Clear();
        foreach (var run in runs.Where(run => run is not null))
        {
            History.Add(new(
                run.FinishedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
                AutoUpdateText.Result(run, _localizer),
                string.Join(" · ", AutoUpdateText.DetailLines(run, _localizer))));
        }

        OnPropertyChanged(nameof(AppsHeader));
        OnPropertyChanged(nameof(LastRunText));
    }

    private void ApplyAppFilter()
    {
        var query = AppSearchQuery.Trim();
        FilteredApps.Clear();
        foreach (var app in Apps)
        {
            if (string.IsNullOrEmpty(query) || app.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                FilteredApps.Add(app);
        }
    }

    private void OnAppPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_showing || sender is not AutoUpdateAppItem app || e.PropertyName != nameof(AutoUpdateAppItem.IsIncluded))
            return;

        OnPropertyChanged(nameof(AppsHeader));
        var packageFamilyName = app.PackageFamilyName;
        var included = app.IsIncluded;
        StartSave(settings => settings.WithAppIncluded(packageFamilyName, included));
    }

    private void Save(Func<AutoUpdateSettings, AutoUpdateSettings> change)
    {
        if (!_showing)
            StartSave(change);
    }

    private Task StartSave(Func<AutoUpdateSettings, AutoUpdateSettings> change)
    {
        if (_resetting)
        {
            Show(_autoUpdate.Current);
            return Task.CompletedTask;
        }
        return PendingSave = SaveAsync(change, ++_saveRevision);
    }

    private async Task SaveAsync(Func<AutoUpdateSettings, AutoUpdateSettings> change, int revision)
    {
        try
        {
            await _autoUpdate.UpdateAsync(change);
            if (revision == _saveRevision)
            {
                ErrorMessage = null;
                Show(_autoUpdate.Current);
            }
        }
        catch (AutoUpdateScheduleException)
        {
            if (revision == _saveRevision)
                ShowFailure();
        }
        catch (Exception error)
        {
            _logger.LogError(error, "Failed to save the automatic update settings");
            if (revision == _saveRevision)
                ShowFailure();
        }
    }

    private void ShowFailure()
    {
        ErrorMessage = _localizer.Get("Settings_AutoUpdateSaveFailed");
        Show(_autoUpdate.Current);
    }

    /// <summary>Shows saved values without saving them again.</summary>
    private void Show(AutoUpdateSettings settings)
    {
        _showing = true;
        try
        {
            IsEnabled = settings.Enabled;
            SelectedIntervalIndex = Array.IndexOf(Intervals, settings.Interval);
            SkipOnMeteredConnection = settings.SkipOnMeteredConnection;
            SkipOnBatterySaver = settings.SkipOnBatterySaver;
            DeleteAfterUpdate = settings.DeleteAfterUpdate;
            foreach (var app in Apps)
                app.IsIncluded = !settings.IsExcluded(app.PackageFamilyName);
        }
        finally
        {
            _showing = false;
        }
        OnPropertyChanged(nameof(AppsHeader));
        PreferencesChanged?.Invoke(this, EventArgs.Empty);
    }
}
