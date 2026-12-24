using Raven.Contracts.Services;
using Raven.Core.Jobs;
using Raven.Tests.Settings;
using Raven.ViewModels;

namespace Raven.Tests.AppAdapters;

public sealed class UpdateDialogViewModelTests
{
    private static GitHubReleaseInfo Release(bool current = false) =>
        new("v2", new Version(2, 0), new Version(current ? 2 : 1, 0), "Raven.zip", "https://example.invalid/app");

    private sealed class Updater : IAppUpdater
    {
        public Exception? Failure { get; init; }
        public int Checks { get; private set; }
        public bool IsWinGetManaged { get; init; }
        public bool IsUnsupportedLocation { get; init; }
        public bool CompleteDownload { get; init; }
        public GitHubReleaseInfo Result { get; init; } = Release();
        public Action? Started { get; init; }
        public Task<GitHubReleaseInfo> GetLatestAsync(CancellationToken cancellationToken)
        {
            Checks++;
            return Failure is null ? Task.FromResult(Result) : Task.FromException<GitHubReleaseInfo>(Failure);
        }
        public Task StartUpdateAsync(GitHubReleaseInfo release, IProgress<double>? progress, CancellationToken cancellationToken)
        {
            Started?.Invoke();
            return CompleteDownload ? Task.CompletedTask : Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    private sealed class Lifetime : IAppLifetime
    {
        public bool Exited { get; private set; }
        public Task ExitAsync()
        {
            Exited = true;
            return Task.CompletedTask;
        }
        public Task RestartAsync() => Task.CompletedTask;
    }

    [Fact]
    public async Task UnsupportedLocation_ShowsManualGuidance()
    {
        using var model = new UpdateDialogViewModel(new Updater { IsUnsupportedLocation = true }, new Lifetime(), TestBackgroundWork.Idle(), TestLocalizer.Instance,
            new MemorySettingsStore(), Microsoft.Extensions.Logging.Abstractions.NullLogger<UpdateDialogViewModel>.Instance);
        await model.PrepareAsync(Release());
        Assert.Equal("Settings_UpdaterUnsupportedLocationContent", model.Message);
        Assert.Equal("Settings_AppUpdatesButton/Content", model.PrimaryText);
    }

    [Fact]
    public async Task WinGetManagedUpdate_ShowsInstructions_AndNeverOffersTheSelfUpdateAction()
    {
        using var model = new UpdateDialogViewModel(new Updater { IsWinGetManaged = true }, new Lifetime(), TestBackgroundWork.Idle(), TestLocalizer.Instance, new MemorySettingsStore(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<UpdateDialogViewModel>.Instance);
        await model.PrepareAsync(Release());
        Assert.Equal(UpdateDialogState.Managed, model.State);
        Assert.Equal("Settings_UpdaterWinGetContent", model.Message);
        Assert.Equal("Settings_AppUpdatesButton/Content", model.PrimaryText);
    }

    [Fact]
    public async Task ManualCheck_EndsInUpToDate()
    {
        var updater = new Updater { Result = Release(current: true) };
        using var model = new UpdateDialogViewModel(updater, new Lifetime(), TestBackgroundWork.Idle(), TestLocalizer.Instance, new MemorySettingsStore(), Microsoft.Extensions.Logging.Abstractions.NullLogger<UpdateDialogViewModel>.Instance);
        await model.PrepareAsync();
        Assert.Equal(UpdateDialogState.UpToDate, model.State);
        Assert.Equal(1, updater.Checks);
    }

    [Fact]
    public async Task PrefetchedRelease_UsesTheSameFlowWithoutAnotherCheck()
    {
        var updater = new Updater();
        using var model = new UpdateDialogViewModel(updater, new Lifetime(), TestBackgroundWork.Idle(), TestLocalizer.Instance, new MemorySettingsStore(), Microsoft.Extensions.Logging.Abstractions.NullLogger<UpdateDialogViewModel>.Instance);
        await model.PrepareAsync(Release());
        Assert.Equal(UpdateDialogState.Available, model.State);
        Assert.Equal(0, updater.Checks);
    }
    [Fact]
    public async Task CancelDownload_ReturnsToAvailable_WithoutExiting()
    {
        using var model = new UpdateDialogViewModel(new Updater(), new Lifetime(), TestBackgroundWork.Idle(), TestLocalizer.Instance, new MemorySettingsStore(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<UpdateDialogViewModel>.Instance);
        await model.PrepareAsync(Release());
        var downloading = model.PrimaryActionCommand.ExecuteAsync(null);
        Assert.Equal(UpdateDialogState.Downloading, model.State);
        Assert.False(model.CanAct);
        model.Cancel();
        await downloading;
        Assert.Equal(UpdateDialogState.Available, model.State);
    }
    [Fact]
    public async Task FailedCheck_ShowsErrorAndAllowsRetry()
    {
        using var model = new UpdateDialogViewModel(new Updater { Failure = new IOException("offline") },
            new Lifetime(), TestBackgroundWork.Idle(), TestLocalizer.Instance, new MemorySettingsStore(), Microsoft.Extensions.Logging.Abstractions.NullLogger<UpdateDialogViewModel>.Instance);
        await model.PrepareAsync();
        Assert.Equal(UpdateDialogState.Error, model.State);
        Assert.True(model.PrimaryActionCommand.CanExecute(null));
    }

    [Fact]
    public async Task StartupPreference_FailedSaveRestoresSavedValue()
    {
        var settings = new ControlledPreferenceStore
        {
            BeforeSave = (_, _) => Task.FromException(new IOException("Settings are read-only")),
        };
        using var model = CreatePreferenceModel(settings);
        await model.PrepareAsync(Release());

        model.CheckOnStartup = false;
        await model.EndAsync();

        Assert.True(model.CheckOnStartup);
        Assert.True(await settings.GetAsync(RavenSettings.CheckForAppUpdatesOnStartup));
        Assert.True(model.HasStartupPreferenceError);
        Assert.Equal("Settings_PreferenceSaveFailed", model.StartupPreferenceErrorMessage);
        Assert.Equal(UpdateDialogState.Available, model.State);
    }

    [Fact]
    public async Task StartupPreference_RetrySavesTheChoiceAndClearsFeedback()
    {
        var settings = new ControlledPreferenceStore
        {
            BeforeSave = (attempt, _) => attempt == 1
                ? Task.FromException(new IOException("Settings are read-only"))
                : Task.CompletedTask,
        };
        using var model = CreatePreferenceModel(settings);
        await model.PrepareAsync(Release());

        model.CheckOnStartup = false;
        Assert.True(model.HasStartupPreferenceError);

        model.CheckOnStartup = false;
        await model.EndAsync();

        Assert.False(model.CheckOnStartup);
        Assert.False(await settings.GetAsync(RavenSettings.CheckForAppUpdatesOnStartup));
        Assert.False(model.HasStartupPreferenceError);
        Assert.Null(model.StartupPreferenceErrorMessage);
    }

    [Fact]
    public async Task StartupPreference_ClosingWaitsForPendingSave()
    {
        var finishSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = new ControlledPreferenceStore { BeforeSave = (_, _) => finishSave.Task };
        using var model = CreatePreferenceModel(settings);
        await model.PrepareAsync(Release());

        model.CheckOnStartup = false;
        var closing = model.EndAsync();
        try
        {
            Assert.False(closing.IsCompleted);
        }
        finally
        {
            finishSave.TrySetResult();
            await closing;
            await settings.DrainAsync();
        }

        Assert.False(await settings.GetAsync(RavenSettings.CheckForAppUpdatesOnStartup));
    }

    [Fact]
    public async Task StartupPreference_SelfUpdateExitWaitsForPendingSave()
    {
        var finishSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = new ControlledPreferenceStore { BeforeSave = (_, _) => finishSave.Task };
        var lifetime = new Lifetime();
        using var model = new UpdateDialogViewModel(new Updater { CompleteDownload = true }, lifetime,
            TestBackgroundWork.Idle(), TestLocalizer.Instance, settings, Microsoft.Extensions.Logging.Abstractions.NullLogger<UpdateDialogViewModel>.Instance);
        await model.PrepareAsync(Release());

        model.CheckOnStartup = false;
        var updating = model.PrimaryActionCommand.ExecuteAsync(null);
        try
        {
            Assert.False(lifetime.Exited);
        }
        finally
        {
            finishSave.TrySetResult();
            await updating;
            await settings.DrainAsync();
        }

        Assert.True(lifetime.Exited);
        Assert.False(await settings.GetAsync(RavenSettings.CheckForAppUpdatesOnStartup));
    }

    [Fact]
    public async Task StartupPreference_RapidTogglesKeepLatestDurableValue()
    {
        var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = new ControlledPreferenceStore
        {
            BeforeSave = (attempt, _) => attempt == 1 ? finishFirst.Task : Task.CompletedTask,
        };
        using var model = CreatePreferenceModel(settings);
        await model.PrepareAsync(Release());

        model.CheckOnStartup = false;
        model.CheckOnStartup = true;
        var closing = model.EndAsync();
        finishFirst.TrySetResult();
        await closing;
        await settings.DrainAsync();

        Assert.True(model.CheckOnStartup);
        Assert.True(await settings.GetAsync(RavenSettings.CheckForAppUpdatesOnStartup));
    }

    [Fact]
    public async Task StartupPreference_EarlierFailureDoesNotOverwriteNewerToggle()
    {
        var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = new ControlledPreferenceStore
        {
            BeforeSave = async (attempt, _) =>
            {
                if (attempt == 1)
                {
                    await finishFirst.Task;
                    throw new IOException("First preference save failed");
                }
                if (attempt == 2)
                {
                    secondStarted.TrySetResult();
                    await finishSecond.Task;
                }
            },
        };
        using var model = CreatePreferenceModel(settings);
        await model.PrepareAsync(Release());

        model.CheckOnStartup = false;
        model.CheckOnStartup = true;
        model.CheckOnStartup = false;
        var closing = model.EndAsync();
        try
        {
            finishFirst.TrySetResult();
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.False(model.CheckOnStartup);
            Assert.False(model.HasStartupPreferenceError);
        }
        finally
        {
            finishFirst.TrySetResult();
            finishSecond.TrySetResult();
            await closing;
            await settings.DrainAsync();
        }

        Assert.False(model.CheckOnStartup);
        Assert.False(await settings.GetAsync(RavenSettings.CheckForAppUpdatesOnStartup));
        Assert.False(model.HasStartupPreferenceError);
    }

    private static UpdateDialogViewModel CreatePreferenceModel(ISettingsStore settings) =>
        new(new Updater(), new Lifetime(), TestBackgroundWork.Idle(), TestLocalizer.Instance, settings,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<UpdateDialogViewModel>.Instance);

    private sealed class ControlledPreferenceStore : ISettingsStore
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Task> _saves = new();
        private int _attempt;
        private bool _saved = true;
        public Func<int, bool, Task>? BeforeSave { get; init; }

        public Task<T> GetAsync<T>(Setting<T> setting) => Task.FromResult(
            setting.Key == RavenSettings.CheckForAppUpdatesOnStartup.Key ? (T)(object)_saved : setting.Default);

        public Task SetAsync<T>(Setting<T> setting, T value)
        {
            if (setting.Key != RavenSettings.CheckForAppUpdatesOnStartup.Key)
                throw new InvalidOperationException("Unexpected preference");
            var save = SaveAsync((bool)(object)value!);
            _saves.Enqueue(save);
            return save;
        }

        private async Task SaveAsync(bool value)
        {
            var attempt = Interlocked.Increment(ref _attempt);
            if (BeforeSave is { } beforeSave)
                await beforeSave(attempt, value);
            _saved = value;
        }

        public async Task DrainAsync()
        {
            Task[] snapshot;
            do
            {
                snapshot = _saves.ToArray();
                try { await Task.WhenAll(snapshot); }
                catch (IOException) { }
            }
            while (!snapshot.SequenceEqual(_saves.ToArray()));
        }
    }

    [Fact]
    public async Task StartupPreference_LoadsWithTheDialogAndSavesWhenChanged()
    {
        var settings = new MemorySettingsStore();
        settings.Values[RavenSettings.CheckForAppUpdatesOnStartup.Key] = false;
        using var model = new UpdateDialogViewModel(new Updater(), new Lifetime(), TestBackgroundWork.Idle(), TestLocalizer.Instance, settings,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<UpdateDialogViewModel>.Instance);
        await model.PrepareAsync(Release());
        Assert.False(model.CheckOnStartup);
        model.CheckOnStartup = true;
        Assert.Equal(true, settings.Values[RavenSettings.CheckForAppUpdatesOnStartup.Key]);
    }

    [Fact]
    public async Task Busy_UpdateCancelsTheWorkBeforeDownloading()
    {
        var dispatcher = new TestUiDispatcher();
        var work = TestBackgroundWork.Create(dispatcher, out var downloads);
        using var _ = downloads;
        using var job = new CancellationTokenSource();
        downloads.TryBeginJob(new("busy", StoreListings.Library.InstallerType.Packaged, StoreListings.Library.Market.US, StoreListings.Library.Lang.en), job);
        // The job ends when cancelled, as PackageJobRunner's would.
        job.Token.Register(() => downloads.EndJob("busy", job));
        bool? stoppedFirst = null;
        var lifetime = new Lifetime();
        using var model = new UpdateDialogViewModel(
            new Updater { CompleteDownload = true, Started = () => stoppedFirst = job.IsCancellationRequested && !work.IsBusy },
            lifetime, work, TestLocalizer.Instance, new MemorySettingsStore(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<UpdateDialogViewModel>.Instance);
        await model.PrepareAsync(Release());
        Assert.True(model.ShowWorkWarning);

        // On the UI thread, where CancelAll cancels each claim.
        Task updating = null!;
        dispatcher.Execute(() => updating = model.PrimaryActionCommand.ExecuteAsync(null));
        await updating.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.True(stoppedFirst);
        Assert.True(lifetime.Exited);
    }
}
