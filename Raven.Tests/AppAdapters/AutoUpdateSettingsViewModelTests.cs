using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.AutoUpdate;
using Raven.Core.Packages;
using Raven.Core.Persistence;
using Raven.Tests.AutoUpdate;
using Raven.Tests.Settings;
using Raven.ViewModels;

namespace Raven.Tests.AppAdapters;

public sealed class AutoUpdateSettingsViewModelTests
{
    private readonly FakeSchtasks _schtasks = new();
    private readonly MemorySettingsStore _settings = new();
    private readonly FakeInstalledPackages _installed = new();
    private readonly MemoryHistoryStore _history = new();
    private readonly ListLogger<AutoUpdateSettingsViewModel> _logger = new();

    // Preference changes may read the retired task definition; these assertions track mutations.
    private static string[] Commands(FakeSchtasks fake) => [.. fake.Calls.Where(call => call[0] != "/Query").Select(call => call[0])];

    private async Task<(AutoUpdateService Service, AutoUpdateSettingsViewModel Model)> CreateAsync(AutoUpdateSettings? saved = null)
    {
        if (saved is not null)
            _settings.Values[RavenSettings.AutoUpdate.Key] = saved;

        var service = _schtasks.CreateService(_settings);
        await service.InitializeAsync();
        return (service, new AutoUpdateSettingsViewModel(service, _installed, () => _history, TestLocalizer.Instance, _logger));
    }

    [Fact]
    public async Task ShowsTheSavedPreferences()
    {
        var (_, model) = await CreateAsync(new AutoUpdateSettings { Enabled = true, Interval = AutoUpdateInterval.Weekly, SkipOnMeteredConnection = false });

        Assert.True(model.IsEnabled);
        Assert.Equal(2, model.SelectedIntervalIndex);
        Assert.False(model.SkipOnMeteredConnection);
        Assert.True(model.SkipOnBatterySaver);
        Assert.Equal(4, model.IntervalNames.Count);
        Assert.Empty(_schtasks.Calls);
    }

    [Fact]
    public async Task DeleteAfterUpdate_LoadsTrueByDefault_AndSavesChange()
    {
        var (service, model) = await CreateAsync();
        Assert.True(model.DeleteAfterUpdate);

        model.DeleteAfterUpdate = false;
        await model.PendingSave;

        Assert.False(service.Current.DeleteAfterUpdate);
        Assert.False((await _settings.GetAsync(RavenSettings.AutoUpdate)).DeleteAfterUpdate);
    }

    [Fact]
    public async Task Enabling_RegistersTheTask()
    {
        var (service, model) = await CreateAsync();

        model.IsEnabled = true;
        await model.PendingSave;

        Assert.True(service.Current.Enabled);
        Assert.Equal(["/Create"], Commands(_schtasks));
        Assert.False(model.HasError);
    }

    [Fact]
    public async Task Enabling_WhenRegistrationFails_ShowsAnErrorAndTurnsBackOff()
    {
        _schtasks.ExitCodes["/Create"] = 1;
        var (service, model) = await CreateAsync();

        model.IsEnabled = true;
        await model.PendingSave;

        Assert.False(model.IsEnabled);
        Assert.False(service.Current.Enabled);
        Assert.True(model.HasError);
        Assert.Equal("Settings_AutoUpdateSaveFailed", model.ErrorMessage);
        Assert.Equal(["/Create"], Commands(_schtasks));
    }

    [Fact]
    public async Task ASuccessfulChange_ClearsTheError()
    {
        _schtasks.ExitCodes["/Create"] = 1;
        var (_, model) = await CreateAsync();
        model.IsEnabled = true;
        await model.PendingSave;
        Assert.True(model.HasError);

        model.SkipOnMeteredConnection = false;
        await model.PendingSave;

        Assert.False(model.HasError);
        Assert.False((await _settings.GetAsync(RavenSettings.AutoUpdate)).SkipOnMeteredConnection);
    }

    [Fact]
    public async Task AnUnexpectedFailure_IsLoggedAndShownTheSameWay()
    {
        var service = new AutoUpdateService(new FailingStore(_settings), _schtasks.CreateScheduler(), NullLogger<AutoUpdateService>.Instance);
        var model = new AutoUpdateSettingsViewModel(service, _installed, () => _history, TestLocalizer.Instance, _logger);

        model.SkipOnBatterySaver = false;
        await model.PendingSave;

        Assert.Equal("Settings_AutoUpdateSaveFailed", model.ErrorMessage);
        Assert.True(model.SkipOnBatterySaver);
        Assert.Contains(_logger.Entries, e => e.Level == LogLevel.Error && e.Exception is IOException);
    }

    [Fact]
    public async Task SelectingMonthly_SavesACalendarMonthSchedule()
    {
        var (service, model) = await CreateAsync(new AutoUpdateSettings { Enabled = true });

        model.SelectedIntervalIndex = 3;
        await model.PendingSave;

        Assert.Equal(AutoUpdateInterval.Monthly, service.Current.Interval);
        Assert.Contains("ScheduleByMonth", Encoding.Unicode.GetString(_schtasks.LastXmlBytes!));
        Assert.Equal(["/Create"], Commands(_schtasks));
        Assert.False(model.HasError);
    }

    [Fact]
    public async Task ChangingTheInterval_ReRegisters()
    {
        var (service, model) = await CreateAsync(new AutoUpdateSettings { Enabled = true });

        model.SelectedIntervalIndex = 0;
        await model.PendingSave;

        Assert.Equal(AutoUpdateInterval.TwelveHours, service.Current.Interval);
        Assert.Equal(["/Create"], Commands(_schtasks));
        Assert.Contains("PT12H", Encoding.Unicode.GetString(_schtasks.LastXmlBytes!));
    }

    [Fact]
    public async Task Load_ListsInstalledAppsByName_WithExcludedOnesUnchecked()
    {
        _installed.Apps = [App("Zune_x", "Zune"), App("alpha_x", "alpha")];
        var (_, model) = await CreateAsync(new AutoUpdateSettings { ExcludedPackageFamilies = ["ZUNE_X"] });

        await model.LoadCommand.ExecuteAsync(null);

        Assert.Equal(["alpha", "Zune"], model.Apps.Select(a => a.Name));
        Assert.True(model.Apps[0].IsIncluded);
        Assert.False(model.Apps[1].IsIncluded);
        Assert.Equal("Zune_x", model.Apps[1].PackageFamilyName);
        Assert.Empty(_schtasks.Calls);
    }

    [Fact]
    public async Task UncheckingAnApp_ExcludesIt_AndUpdatesTheHeader()
    {
        _installed.Apps = [App("alpha_x", "alpha"), App("beta_x", "beta")];
        var (service, model) = await CreateAsync();
        await model.LoadCommand.ExecuteAsync(null);
        var raised = new List<string?>();
        model.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        model.Apps[0].IsIncluded = false;
        await model.PendingSave;

        Assert.True(service.Current.IsExcluded("alpha_x"));
        Assert.False(service.Current.IsExcluded("beta_x"));
        Assert.Contains(nameof(AutoUpdateSettingsViewModel.AppsHeader), raised);
    }

    [Fact]
    public async Task CheckingAnApp_IncludesItAgain()
    {
        _installed.Apps = [App("alpha_x", "alpha")];
        var (service, model) = await CreateAsync(new AutoUpdateSettings { ExcludedPackageFamilies = ["alpha_x"] });
        await model.LoadCommand.ExecuteAsync(null);

        model.Apps[0].IsIncluded = true;
        await model.PendingSave;

        Assert.False(service.Current.IsExcluded("alpha_x"));
    }

    [Fact]
    public async Task EnablingAnApp_EnablesGlobalUpdatesAndIncludesOnlyThatFamilyInOneSave()
    {
        _installed.Apps = [App("alpha_x", "alpha"), App("beta_x", "beta"), App("gamma_x", "gamma")];
        _settings.Values[RavenSettings.AutoUpdate.Key] = new AutoUpdateSettings
        {
            Interval = AutoUpdateInterval.Weekly,
            SkipOnMeteredConnection = false,
            SkipOnBatterySaver = false,
            ExcludedPackageFamilies = ["ALPHA_X", "beta_x"],
        };
        var store = new RecordingSettingsStore(_settings);
        var service = new AutoUpdateService(store, _schtasks.CreateScheduler(), NullLogger<AutoUpdateService>.Instance);
        await service.InitializeAsync();
        var model = new AutoUpdateSettingsViewModel(service, _installed, () => _history, TestLocalizer.Instance, _logger);
        await model.LoadCommand.ExecuteAsync(null);
        var projected = new List<(bool Main, bool AlphaIncluded, bool AlphaEnabled)>();
        model.PreferencesChanged += (_, _) => projected.Add((model.IsEnabled, model.Apps[0].IsIncluded, model.IsAppEnabled("alpha_x")));
        Assert.False(model.IsAppEnabled("gamma_x"));

        await model.SetAppEnabledAsync("aLpHa_X", true);

        var saved = Assert.Single(store.SavedPreferences);
        Assert.True(saved.Enabled);
        Assert.Empty(saved.ExcludedPackageFamilies);
        Assert.Equal(["aLpHa_X"], saved.IncludedPackageFamilies);
        Assert.Equal(AutoUpdateInterval.Weekly, saved.Interval);
        Assert.False(saved.SkipOnMeteredConnection);
        Assert.False(saved.SkipOnBatterySaver);
        Assert.Equal([(true, true, true)], projected);
        Assert.False(model.IsAppEnabled("beta_x"));
        Assert.False(model.IsAppEnabled("gamma_x"));
        Assert.Equal([true, false, false], model.Apps.Select(app => app.IsIncluded));
        Assert.Equal(["/Create"], Commands(_schtasks));
        Assert.False(model.HasError);
    }

    [Fact]
    public async Task DisablingAnApp_LeavesGlobalUpdatesAndOtherAppSelectionsUnchanged()
    {
        var (service, model) = await CreateAsync(new AutoUpdateSettings
        {
            Enabled = true,
            ExcludedPackageFamilies = ["beta_x"],
        });

        await model.SetAppEnabledAsync("alpha_x", false);
        await model.SetAppEnabledAsync("ALPHA_X", false);

        Assert.True(service.Current.Enabled);
        Assert.True(model.IsEnabled);
        Assert.Equal(["beta_x", "alpha_x"], service.Current.ExcludedPackageFamilies);
        Assert.False(model.IsAppEnabled("alpha_x"));
        Assert.False(model.IsAppEnabled("beta_x"));
        Assert.True(model.IsAppEnabled("gamma_x"));
        Assert.Empty(_schtasks.Calls);
    }

    [Fact]
    public async Task EnablingAnApp_WhenRegistrationFails_PreservesBothSavedPreferences()
    {
        _installed.Apps = [App("alpha_x", "alpha")];
        _schtasks.ExitCodes["/Create"] = 1;
        var (service, model) = await CreateAsync(new AutoUpdateSettings
        {
            ExcludedPackageFamilies = ["ALPHA_X", "beta_x"],
        });
        await model.LoadCommand.ExecuteAsync(null);
        var projected = new List<(bool Main, bool Included, bool Enabled, bool Error)>();
        model.PreferencesChanged += (_, _) => projected.Add((model.IsEnabled, model.Apps[0].IsIncluded, model.IsAppEnabled("alpha_x"), model.HasError));

        await model.SetAppEnabledAsync("alpha_x", true);

        var saved = await _settings.GetAsync(RavenSettings.AutoUpdate);
        Assert.False(saved.Enabled);
        Assert.Equal(["ALPHA_X", "beta_x"], saved.ExcludedPackageFamilies);
        Assert.False(service.Current.Enabled);
        Assert.Equal([(false, false, false, true)], projected);
    }

    [Fact]
    public async Task ChangingASettingsApp_NotifiesSubscribersAfterItsSavedStateIsProjected()
    {
        _installed.Apps = [App("alpha_x", "alpha")];
        var (_, model) = await CreateAsync(new AutoUpdateSettings { Enabled = true });
        await model.LoadCommand.ExecuteAsync(null);
        var projected = new List<(bool Included, bool Enabled)>();
        model.PreferencesChanged += (_, _) => projected.Add((model.Apps[0].IsIncluded, model.IsAppEnabled("alpha_x")));

        model.Apps[0].IsIncluded = false;
        await model.PendingSave;
        model.Apps[0].IsIncluded = true;
        await model.PendingSave;

        Assert.Equal([(false, false), (true, true)], projected);
    }

    [Fact]
    public async Task ChangingASettingsApp_WhenSavingFails_RestoresItsSavedInclusion()
    {
        _installed.Apps = [App("alpha_x", "alpha")];
        var service = new AutoUpdateService(new FailingStore(_settings), _schtasks.CreateScheduler(), NullLogger<AutoUpdateService>.Instance);
        var model = new AutoUpdateSettingsViewModel(service, _installed, () => _history, TestLocalizer.Instance, _logger);
        await model.LoadCommand.ExecuteAsync(null);
        var projected = new List<(bool Included, bool Error)>();
        model.PreferencesChanged += (_, _) => projected.Add((model.Apps[0].IsIncluded, model.HasError));

        model.Apps[0].IsIncluded = false;
        await model.PendingSave;

        Assert.True(model.Apps[0].IsIncluded);
        Assert.False(service.Current.IsExcluded("alpha_x"));
        Assert.True(model.HasError);
        Assert.Equal([(true, true)], projected);
    }

    [Fact]
    public async Task Load_ShowsHistoryNewestFirst()
    {
        var newest = new DateTimeOffset(2026, 10, 31, 14, 30, 0, TimeSpan.Zero);
        _history.Runs =
        [
            new(newest, AutoUpdateOutcome.Completed, ["App A"], ["App B"]),
            new(newest.AddDays(-1), AutoUpdateOutcome.SkippedBatterySaver, [], []),
        ];
        var (_, model) = await CreateAsync();

        await model.LoadCommand.ExecuteAsync(null);

        Assert.Equal(2, model.History.Count);
        Assert.Equal(newest.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), model.History[0].When);
        Assert.Equal("AutoUpdate_ResultUpdated", model.History[0].Result);
        Assert.Equal("AutoUpdate_UpdatedApps · AutoUpdate_FailedApps", model.History[0].Details);
        Assert.Equal("AutoUpdate_ResultSkippedBatterySaver", model.History[1].Result);
        Assert.Equal("", model.History[1].Details);
        Assert.Equal("Settings_AutoUpdateLastRun", model.LastRunText);
    }

    [Fact]
    public async Task LoadingAgain_ShowsRunsWrittenByTheBackgroundProcess()
    {
        var directory = Directory.CreateTempSubdirectory("raven-auto-update-history-");
        try
        {
            var path = Path.Combine(directory.FullName, "history.json");
            var earlier = new AutoUpdateRunSummary(new DateTimeOffset(2026, 10, 31, 14, 30, 0, TimeSpan.Zero),
                AutoUpdateOutcome.SkippedBatterySaver, [], []);
            await new PersistentListStore<AutoUpdateRunSummary>(path, AutoUpdateRunSummary.JsonTypeInfo).SaveAsync([earlier]);
            var service = _schtasks.CreateService(_settings);
            var model = new AutoUpdateSettingsViewModel(service, _installed,
                () => new PersistentListStore<AutoUpdateRunSummary>(path, AutoUpdateRunSummary.JsonTypeInfo, readOnly: true),
                TestLocalizer.Instance, _logger);
            await model.LoadCommand.ExecuteAsync(null);
            Assert.Single(model.History);

            var latest = new AutoUpdateRunSummary(earlier.FinishedAt.AddDays(1),
                AutoUpdateOutcome.Completed, ["New app"], []);
            await new PersistentListStore<AutoUpdateRunSummary>(path, AutoUpdateRunSummary.JsonTypeInfo).SaveAsync([latest, earlier]);

            await model.LoadCommand.ExecuteAsync(null);

            Assert.Equal(2, model.History.Count);
            Assert.Equal("AutoUpdate_ResultUpdated", model.History[0].Result);
            Assert.Equal("AutoUpdate_UpdatedApps", model.History[0].Details);
            Assert.Equal("AutoUpdate_ResultSkippedBatterySaver", model.History[1].Result);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Load_AfterPreferencesWereReset_ShowsTheDefaults()
    {
        var (service, model) = await CreateAsync(new AutoUpdateSettings
        {
            Enabled = true,
            Interval = AutoUpdateInterval.Weekly,
            SkipOnMeteredConnection = false,
            SkipOnBatterySaver = false,
        });
        await service.ResetToDefaultAsync();

        await model.LoadCommand.ExecuteAsync(null);

        Assert.False(model.IsEnabled);
        Assert.Equal(1, model.SelectedIntervalIndex);
        Assert.True(model.SkipOnMeteredConnection);
        Assert.True(model.SkipOnBatterySaver);
    }

    [Fact]
    public async Task Load_WhileSaving_WaitsWithoutRestoringStalePreferences()
    {
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = new AutoUpdateScheduler(@"C:\Apps\Raven\Raven.exe", FakeSchtasks.UserSid, async (_, _) =>
        {
            saving.TrySetResult();
            await finishSave.Task;
            return new SchtasksResult(0, "");
        }, NullLogger<AutoUpdateScheduler>.Instance);
        var service = new AutoUpdateService(_settings, scheduler, NullLogger<AutoUpdateService>.Instance);
        var model = new AutoUpdateSettingsViewModel(service, _installed, () => _history, TestLocalizer.Instance, _logger);
        model.IsEnabled = true;

        try
        {
            await saving.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var load = model.LoadCommand.ExecuteAsync(null);

            Assert.True(model.IsEnabled);
            Assert.False(load.IsCompleted);
            finishSave.TrySetResult();
            await load;

            Assert.True(model.IsEnabled);
            Assert.True(service.Current.Enabled);
        }
        finally
        {
            finishSave.TrySetResult();
            await model.PendingSave;
        }
    }

    [Fact]
    public async Task Load_WhenAnotherSaveStartsWhileWaiting_PreservesTheLatestPreference()
    {
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirstSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = new DelayedDisableSettingsStore(_settings);
        var scheduler = new AutoUpdateScheduler(@"C:\Apps\Raven\Raven.exe", FakeSchtasks.UserSid, async (arguments, _) =>
        {
            if (arguments[0] == "/Create")
            {
                saving.TrySetResult();
                await finishFirstSave.Task.ConfigureAwait(false);
            }
            return new SchtasksResult(0, "");
        }, NullLogger<AutoUpdateScheduler>.Instance);
        var service = new AutoUpdateService(settings, scheduler, NullLogger<AutoUpdateService>.Instance);
        var model = new AutoUpdateSettingsViewModel(service, _installed, () => _history, TestLocalizer.Instance, _logger);
        var context = new QueuedSynchronizationContext();
        Task load = Task.CompletedTask;
        context.Execute(() => model.IsEnabled = true);

        try
        {
            await saving.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            context.Execute(() => load = model.LoadCommand.ExecuteAsync(null));
            context.Execute(() => model.IsEnabled = false);
            finishFirstSave.TrySetResult();
            await settings.Disabling.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await context.Posted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            context.RunPending();

            Assert.False(model.IsEnabled);
            Assert.False(load.IsCompleted);

            settings.FinishDisable.TrySetResult();
            await context.NextPost.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            context.RunPending();
            await load;

            Assert.False(model.IsEnabled);
            Assert.False(service.Current.Enabled);
        }
        finally
        {
            finishFirstSave.TrySetResult();
            settings.FinishDisable.TrySetResult();
            await context.NextPost.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            context.RunPending();
            await model.PendingSave;
        }
    }

    [Fact]
    public async Task Load_WithoutHistory_SaysItHasNotRun()
    {
        var (_, model) = await CreateAsync();

        await model.LoadCommand.ExecuteAsync(null);

        Assert.Empty(model.History);
        Assert.Equal("Settings_AutoUpdateNeverRun", model.LastRunText);
    }

    [Fact]
    public async Task Load_RaisesTheLastRunText()
    {
        _history.Runs = [new(DateTimeOffset.UtcNow, AutoUpdateOutcome.Completed, [], [])];
        var (_, model) = await CreateAsync();
        var raised = new List<string?>();
        model.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        await model.LoadCommand.ExecuteAsync(null);

        Assert.Contains(nameof(AutoUpdateSettingsViewModel.LastRunText), raised);
        Assert.Contains(nameof(AutoUpdateSettingsViewModel.AppsHeader), raised);
    }

    [Fact]
    public async Task LoadingTwice_DoesNotDuplicateRows()
    {
        _installed.Apps = [App("alpha_x", "alpha"), App("beta_x", "beta")];
        _history.Runs = [new(DateTimeOffset.UtcNow, AutoUpdateOutcome.Completed, [], [])];
        var (_, model) = await CreateAsync();

        await model.LoadCommand.ExecuteAsync(null);
        await model.LoadCommand.ExecuteAsync(null);

        Assert.Equal(2, model.Apps.Count);
        Assert.Single(model.History);
    }

    [Fact]
    public async Task Load_WhenReadingFails_LogsAndLeavesTheListsEmpty()
    {
        _installed.Throw = true;
        _history.Throw = true;
        var (_, model) = await CreateAsync();

        await model.LoadCommand.ExecuteAsync(null);

        Assert.Empty(model.Apps);
        Assert.Empty(model.History);
        Assert.Equal("Settings_AutoUpdateNeverRun", model.LastRunText);
        Assert.Equal(2, _logger.Entries.Count(e => e.Level == LogLevel.Error));
    }

    [Fact]
    public async Task AppSearchQuery_FiltersVisibleApps_WithoutChangingSelectionOrHeader()
    {
        _installed.Apps = [App("Alpha_x", "Alpha"), App("Beta_x", "Beta"), App("Almanac_x", "Almanac")];
        var (service, model) = await CreateAsync();

        await model.LoadCommand.ExecuteAsync(null);
        Assert.Equal(["Almanac", "Alpha", "Beta"], model.FilteredApps.Select(a => a.Name));

        model.AppSearchQuery = "  al ";
        Assert.Equal(["Almanac", "Alpha"], model.FilteredApps.Select(a => a.Name));
        Assert.Equal(3, model.Apps.Count);
        Assert.Equal(3, model.Apps.Count(a => a.IsIncluded));

        model.FilteredApps[0].IsIncluded = false;
        await model.PendingSave;
        Assert.Contains("Almanac_x", service.Current.ExcludedPackageFamilies);
        Assert.Equal(2, model.Apps.Count(a => a.IsIncluded));

        model.AppSearchQuery = string.Empty;
        Assert.Equal(["Almanac", "Alpha", "Beta"], model.FilteredApps.Select(a => a.Name));
    }

    private static InstalledPackage App(string family, string name) => new(family, name, new Version(1, 0, 0, 0), "x64");

    private sealed class FakeInstalledPackages : IInstalledPackages
    {
        public IReadOnlyList<InstalledPackage> Apps { get; set; } = [];

        public bool Throw { get; set; }

        public Task<IReadOnlyList<InstalledPackage>> GetStoreAppsAsync(CancellationToken cancellationToken = default) =>
            Throw ? Task.FromException<IReadOnlyList<InstalledPackage>>(new InvalidOperationException("No access.")) : Task.FromResult(Apps);

        public Task<InstalledPackage?> FindAsync(string? packageFamilyName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class MemoryHistoryStore : IPersistentListStore<AutoUpdateRunSummary>
    {
        public List<AutoUpdateRunSummary> Runs { get; set; } = [];

        public bool Throw { get; set; }

        public Task<List<AutoUpdateRunSummary>> LoadAsync() =>
            Throw ? Task.FromException<List<AutoUpdateRunSummary>>(new IOException("Locked.")) : Task.FromResult(Runs.ToList());

        public Task SaveAsync(List<AutoUpdateRunSummary> items) => throw new NotSupportedException("The history is read-only here.");
    }

    private sealed class RecordingSettingsStore(ISettingsStore inner) : ISettingsStore
    {
        public List<AutoUpdateSettings> SavedPreferences { get; } = [];

        public Task<T> GetAsync<T>(Setting<T> setting) => inner.GetAsync(setting);

        public Task SetAsync<T>(Setting<T> setting, T value)
        {
            if (value is AutoUpdateSettings preferences)
                SavedPreferences.Add(preferences);
            return inner.SetAsync(setting, value);
        }
    }

    private sealed class DelayedDisableSettingsStore(ISettingsStore inner) : ISettingsStore
    {
        public TaskCompletionSource Disabling { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishDisable { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<T> GetAsync<T>(Setting<T> setting) => inner.GetAsync(setting);

        public async Task SetAsync<T>(Setting<T> setting, T value)
        {
            if (value is AutoUpdateSettings { Enabled: false })
            {
                Disabling.TrySetResult();
                await FinishDisable.Task.ConfigureAwait(false);
            }
            await inner.SetAsync(setting, value);
        }
    }

    private sealed class QueuedSynchronizationContext : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _callbacks = new();
        public TaskCompletionSource Posted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource NextPost { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void Post(SendOrPostCallback callback, object? state)
        {
            _callbacks.Enqueue((callback, state));
            if (!Posted.TrySetResult())
                NextPost.TrySetResult();
        }

        public void Execute(Action action)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try { action(); }
            finally { SetSynchronizationContext(previous); }
        }

        public void RunPending() => Execute(() =>
        {
            while (_callbacks.TryDequeue(out var callback))
                callback.Callback(callback.State);
        });
    }

    /// <summary>Preferences that can be read but not saved.</summary>
    private sealed class FailingStore(ISettingsStore inner) : ISettingsStore
    {
        public Task<T> GetAsync<T>(Setting<T> setting) => inner.GetAsync(setting);

        public Task SetAsync<T>(Setting<T> setting, T value) => Task.FromException(new IOException("The disk is full."));
    }
}
