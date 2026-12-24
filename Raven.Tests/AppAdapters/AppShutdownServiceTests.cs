using Raven.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Raven.ViewModels;

namespace Raven.Tests.AppAdapters;

public sealed class AppShutdownServiceTests
{
    [Fact]
    public async Task NativeCloseDuringReset_IsDeferredWithoutBlockingTheResetsOwnRestart()
    {
        var exits = 0;
        var flushes = 0;
        var shutdown = new AppShutdownService(() => [],
            () => { flushes++; return Task.CompletedTask; }, _ => { }, () => true);

        await shutdown.CloseWindowAsync(() => exits++);

        Assert.False(shutdown.IsClosing);
        Assert.Equal(0, exits);
        Assert.Equal(0, flushes);
        // Reset eventually requests its own restart; it must not await itself.
        await shutdown.RunAsync(() => exits++);
        Assert.Equal(1, exits);
    }

    [Fact]
    public async Task Close_PersistsDelayedArchitectureAndDialogPreferences()
    {
        var root = Path.Combine(Path.GetTempPath(), "raven-shutdown-tests-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "LocalSettings.json");
        var saved = new SettingsStore(path);
        await saved.SetAsync(RavenSettings.PreferredArchitecture, "x64");
        var settings = new DelayedSettings(saved);
        var architecture = new ArchitectureSelectorService(settings);
        await architecture.InitializeAsync();
        var architectureModel = new ArchitectureSettingsViewModel(architecture, NullLogger<ArchitectureSettingsViewModel>.Instance);
        using var dialog = new UpdateDialogViewModel(null!, null!, TestBackgroundWork.Idle(), TestLocalizer.Instance, settings,
            NullLogger<UpdateDialogViewModel>.Instance);
        await dialog.PrepareAsync(new("v1", new Version(1, 0), new Version(1, 0), "", ""));
        var exited = false;
        var shutdown = new AppShutdownService(() => [architectureModel.PendingSave, dialog.PendingPreferenceSave],
            () => Task.CompletedTask, _ => { });
        Task? closing = null;
        try
        {
            architectureModel.SelectedArchitectureIndex = architectureModel.AllArchitectureNames.IndexOf("X86");
            dialog.CheckOnStartup = false;
            closing = shutdown.RunAsync(() => exited = true);

            Assert.False(exited);
            Assert.False(closing.IsCompleted);
            settings.Release.SetResult();
            await closing;

            var reopened = new SettingsStore(path);
            Assert.Equal("x86", await reopened.GetAsync(RavenSettings.PreferredArchitecture));
            Assert.False(await reopened.GetAsync(RavenSettings.CheckForAppUpdatesOnStartup));
            Assert.True(exited);
        }
        finally
        {
            settings.Release.TrySetResult();
            if (closing is not null) await closing;
            await Task.WhenAll(architectureModel.PendingSave, dialog.PendingPreferenceSave);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Close_AlsoDrainsAPreferenceSaveAdmittedDuringDownloadFlush()
    {
        var flush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var preference = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task pending = Task.CompletedTask;
        var exited = false;
        var shutdown = new AppShutdownService(() =>
        {
            if (ReferenceEquals(pending, preference.Task)) observed.TrySetResult();
            return [pending];
        }, () => flush.Task, _ => { });

        var close = shutdown.RunAsync(() => exited = true);
        pending = preference.Task;
        flush.SetResult();
        await Task.WhenAny(close, observed.Task).WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            Assert.False(exited);
            Assert.False(close.IsCompleted);
        }
        finally
        {
            preference.TrySetResult();
            await close;
        }
        Assert.True(exited);
    }

    [Fact]
    public async Task Close_WaitsForPreferenceSavesBeforeFlushingDownloadsAndExiting()
    {
        var preference = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        var shutdown = new AppShutdownService(() => [preference.Task],
            () => { calls.Add("downloads"); return Task.CompletedTask; },
            enabled => calls.Add(enabled ? "enabled" : "disabled"));

        var close = shutdown.CloseWindowAsync(() => calls.Add("exit"));

        Assert.False(close.IsCompleted);
        Assert.Equal(["disabled"], calls);
        preference.SetResult();
        await close;
        Assert.Equal(["disabled", "downloads", "exit"], calls);
    }

    [Fact]
    public async Task Close_DrainsASaveQueuedWhileAnEarlierSaveCompletes()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task pending = first.Task;
        var exited = false;
        var shutdown = new AppShutdownService(() =>
        {
            if (ReferenceEquals(pending, second.Task)) secondObserved.TrySetResult();
            return [pending];
        }, () => Task.CompletedTask, _ => { });

        var close = shutdown.RunAsync(() => exited = true);
        pending = second.Task;
        first.SetResult();
        await secondObserved.Task.WaitAsync(TestContext.Current.CancellationToken);

        Assert.False(close.IsCompleted);
        Assert.False(exited);
        second.SetResult();
        await close;
        Assert.True(exited);
    }

    [Fact]
    public async Task RepeatedCloseRequests_ShareTheDrainAndPerformOnlyOneExit()
    {
        var flush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exits = 0;
        var shutdown = new AppShutdownService(() => [], () => flush.Task, _ => { });

        var first = shutdown.RunAsync(() => exits++);
        var duplicate = shutdown.RunAsync(() => exits++);
        Assert.Same(first, duplicate);
        flush.SetResult();
        await Task.WhenAll(first, duplicate);
        Assert.Equal(1, exits);
    }

    [Fact]
    public async Task Close_StopsPassesOnceBeforeTheFlush()
    {
        var flush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stops = 0;
        var shutdown = new AppShutdownService(() => [], () => flush.Task, _ => { }, stopPasses: () => stops++);

        var first = shutdown.RunAsync(() => { });
        Assert.Equal(1, stops);
        var joined = shutdown.RunAsync(() => { });
        flush.SetResult();
        await Task.WhenAll(first, joined);

        Assert.Equal(1, stops);
    }

    [Fact]
    public async Task FailedShutdown_RestoresInputAndAllowsAnotherAttempt()
    {
        var enabledStates = new List<bool>();
        var attempts = 0;
        var exits = 0;
        var shutdown = new AppShutdownService(() => [],
            () => ++attempts == 1 ? Task.FromException(new IOException("Flush failed")) : Task.CompletedTask,
            enabledStates.Add);

        await Assert.ThrowsAsync<IOException>(() => shutdown.RunAsync(() => exits++));

        Assert.False(shutdown.IsClosing);
        Assert.Equal([false, true], enabledStates);
        Assert.Equal(0, exits);
        await shutdown.RunAsync(() => exits++);
        Assert.Equal(1, exits);
    }

    [Fact]
    public async Task FailedNativeRestart_RestoresInputAndAllowsAnotherAttempt()
    {
        var inputEnabled = true;
        var shutdown = new AppShutdownService(() => [], () => Task.CompletedTask, enabled => inputEnabled = enabled);

        await Assert.ThrowsAsync<InvalidOperationException>(() => shutdown.RunAsync(() =>
            throw new InvalidOperationException("Native restart refused")));

        Assert.True(inputEnabled);
        Assert.False(shutdown.IsClosing);
        var exited = false;
        await shutdown.RunAsync(() => exited = true);
        Assert.True(exited);
    }

    [Fact]
    public async Task DeclinedElevation_RestoresInputAndAllowsAnotherAttempt()
    {
        var inputEnabled = true;
        var shutdown = new AppShutdownService(() => [], () => Task.CompletedTask, enabled => inputEnabled = enabled);

        await shutdown.RunAsync(() => false);

        Assert.True(inputEnabled);
        Assert.False(shutdown.IsClosing);
        var exited = false;
        await shutdown.RunAsync(() => exited = true);
        Assert.True(exited);
    }

    private sealed class DelayedSettings(ISettingsStore saved) : ISettingsStore
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<T> GetAsync<T>(Setting<T> setting) => saved.GetAsync(setting);
        public async Task SetAsync<T>(Setting<T> setting, T value)
        {
            await Release.Task;
            await saved.SetAsync(setting, value);
        }
    }
}
