using Microsoft.Extensions.Logging.Abstractions;
using Raven.Contracts.Services;
using Raven.Core.AutoUpdate;
using Raven.Core.Platform;
using Raven.Services;
using Raven.Tests.AutoUpdate;
using Raven.Tests.Settings;

namespace Raven.Tests.AppAdapters;

public class StartupTasksTests
{
    [Fact]
    public async Task UnsafeCleanup_DoesNotSuppressPreviousFailure()
    {
        using var fixture = new Raven.Tests.Updates.SelfUpdateFixture();
        var workspace = fixture.DirectoryPath(Guid.NewGuid().ToString("N"));
        File.WriteAllText(Path.Combine(workspace, SelfUpdateFiles.WorkspaceMarker), "owned");
        File.WriteAllText(Path.Combine(workspace, "completed"), string.Empty);
        fixture.Junction(Path.Combine(Path.GetFileName(workspace), "linked"), fixture.DirectoryPath("target"));
        var options = new SelfUpdateOptions { WorkspaceRoot = fixture.Root };
        File.WriteAllText(options.FailureMarkerPath, "copy failed");
        var dialogs = new StartupDialogs();
        dialogs.Confirm.SetResult(false);
        var service = CreateStartupTasks(dialogs, options);
        await service.InitializeAsync();
        Assert.Equal(1, dialogs.Messages);
        Assert.False(File.Exists(options.FailureMarkerPath));
        Assert.True(Directory.Exists(workspace));
    }

    [Fact]
    public async Task PreviousFailure_IsReportedAndAcknowledgedBeforeNormalStartupChecks()
    {
        using var fixture = new Raven.Tests.Updates.SelfUpdateFixture();
        var options = new SelfUpdateOptions { WorkspaceRoot = fixture.Root };
        File.WriteAllText(options.FailureMarkerPath, "copy failed");
        var dialogs = new StartupDialogs();
        var service = CreateStartupTasks(dialogs, options);
        dialogs.Confirm.SetResult(false);
        await service.InitializeAsync();
        Assert.Equal(1, dialogs.Messages);
        Assert.False(File.Exists(options.FailureMarkerPath));
        Assert.Equal(1, dialogs.UpdateChecks);
    }

    [Fact]
    public async Task RepeatedInitialization_SharesOneOrderedStartupSequence()
    {
        using var fixture = new Raven.Tests.Updates.SelfUpdateFixture();
        var dialogs = new StartupDialogs();
        var service = CreateStartupTasks(dialogs, new SelfUpdateOptions { WorkspaceRoot = fixture.Root });
        var first = service.InitializeAsync();
        var second = service.InitializeAsync();
        Assert.Same(first, second);
        await dialogs.ConfirmShown.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(1, dialogs.ConfirmCalls);
        Assert.Equal(0, dialogs.UpdateChecks);
        dialogs.Confirm.SetResult(false);
        await first;
        Assert.Equal(1, dialogs.UpdateChecks);
    }

    [Fact]
    public async Task RefreshesAMissingAutomaticUpdateTask()
    {
        using var fixture = new Raven.Tests.Updates.SelfUpdateFixture();
        var schtasks = new FakeSchtasks { ExitCodes = { ["/Query"] = 1 } };
        var autoUpdate = await EnabledAutoUpdateAsync(schtasks);
        var dialogs = new StartupDialogs();
        dialogs.Confirm.SetResult(false);
        var service = CreateStartupTasks(dialogs, new SelfUpdateOptions { WorkspaceRoot = fixture.Root }, autoUpdate);

        await service.InitializeAsync();

        Assert.Contains(schtasks.Calls, call => call[0] == "/Create");
    }

    [Fact]
    public async Task AutomaticUpdateTaskFailure_DoesNotStopTheOtherStartupTasks()
    {
        using var fixture = new Raven.Tests.Updates.SelfUpdateFixture();
        var schtasks = new FakeSchtasks { ExitCodes = { ["/Query"] = 1, ["/Create"] = 1 } };
        var autoUpdate = await EnabledAutoUpdateAsync(schtasks);
        var dialogs = new StartupDialogs();
        dialogs.Confirm.SetResult(false);
        var service = CreateStartupTasks(dialogs, new SelfUpdateOptions { WorkspaceRoot = fixture.Root }, autoUpdate);

        await service.InitializeAsync();

        Assert.Contains(schtasks.Calls, call => call[0] == "/Create");
        Assert.Equal(1, dialogs.ConfirmCalls);
        Assert.Equal(1, dialogs.UpdateChecks);
    }

    /// <summary>A service whose saved preferences turn automatic updates on for the task's current executable.</summary>
    private static async Task<AutoUpdateService> EnabledAutoUpdateAsync(FakeSchtasks schtasks)
    {
        var settings = new MemorySettingsStore();
        settings.Values[RavenSettings.AutoUpdate.Key] = new AutoUpdateSettings { Enabled = true };
        settings.Values[RavenSettings.AutoUpdateTaskExecutable.Key] = schtasks.CreateScheduler().ExecutablePath;
        var service = schtasks.CreateService(settings);
        await service.InitializeAsync();
        return service;
    }

    private static StartupTasks CreateStartupTasks(StartupDialogs dialogs, SelfUpdateOptions options, AutoUpdateService? autoUpdate = null) =>
        new(dialogs,
            new SideloadingCheckService(NullLogger<SideloadingCheckService>.Instance, (_, _) => 0, 26200),
            new ShellLauncher(NullLogger<ShellLauncher>.Instance), NullLogger<StartupTasks>.Instance, TestLocalizer.Instance,
            new SelfUpdateMaintenance(options, new SelfUpdateFiles()),
            autoUpdate ?? new FakeSchtasks().CreateService(new MemorySettingsStore()));

    private sealed class StartupDialogs : IDialogService
    {
        public TaskCompletionSource<bool> Confirm { get; } = new();
        public TaskCompletionSource ConfirmShown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ConfirmCalls { get; private set; }
        public int UpdateChecks { get; private set; }
        public int Messages { get; private set; }
        public Task<bool> ConfirmAsync(string title, string message, string primaryButtonText, string closeButtonText, bool isDestructive = false)
        { ConfirmCalls++; ConfirmShown.TrySetResult(); return Confirm.Task; }
        public Task CheckForAppUpdatesOnStartupAsync() { UpdateChecks++; return Task.CompletedTask; }
        public Task ShowAppUpdatesAsync() => Task.CompletedTask;
        public Task ShowLicenseAsync() => Task.CompletedTask;
        public Task<PackageVersionTarget?> SelectVersionAsync(string appTitle, IReadOnlyList<Raven.Models.VersionChoice> choices, PackageVersionTarget? selected) =>
            Task.FromResult<PackageVersionTarget?>(null);
        public Task ShowMessageAsync(string title, string message) { Messages++; return Task.CompletedTask; }
        public Task ShowInstallErrorAsync(Exception error) => Task.CompletedTask;
        public Task<CloseChoice> AskCloseWhileBusyAsync() => Task.FromResult(CloseChoice.Stay);
        public Task<bool> ConfirmStopWorkAsync() => Task.FromResult(true);
        public Task<bool> AskDownloadRetryAsync(Exception error) => Task.FromResult(false);
        public Task<PackageInstallOptions?> AskInstallRetryAsync(Exception error, PackageInstallOptions current) => Task.FromResult<PackageInstallOptions?>(null);
    }
}
