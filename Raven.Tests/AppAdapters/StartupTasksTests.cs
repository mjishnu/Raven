using Microsoft.Extensions.Logging.Abstractions;
using Raven.Contracts.Services;
using Raven.Core.Platform;
using Raven.Services;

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
        var service = new StartupTasks(dialogs,
            new SideloadingCheckService(NullLogger<SideloadingCheckService>.Instance, (_, _) => 0, 26200),
            new ShellLauncher(NullLogger<ShellLauncher>.Instance), NullLogger<StartupTasks>.Instance, TestLocalizer.Instance,
            new SelfUpdateMaintenance(options, new SelfUpdateFiles()));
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
        var service = new StartupTasks(dialogs,
            new SideloadingCheckService(NullLogger<SideloadingCheckService>.Instance, (_, _) => 0, 26200),
            new ShellLauncher(NullLogger<ShellLauncher>.Instance), NullLogger<StartupTasks>.Instance, TestLocalizer.Instance,
            new SelfUpdateMaintenance(options, new SelfUpdateFiles()));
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
        var service = new StartupTasks(dialogs,
            new SideloadingCheckService(NullLogger<SideloadingCheckService>.Instance, (_, _) => 0, 26200),
            new ShellLauncher(NullLogger<ShellLauncher>.Instance), NullLogger<StartupTasks>.Instance, TestLocalizer.Instance,
            new SelfUpdateMaintenance(new SelfUpdateOptions { WorkspaceRoot = fixture.Root }, new SelfUpdateFiles()));
        var first = service.InitializeAsync();
        var second = service.InitializeAsync();
        Assert.Same(first, second);
        Assert.Equal(1, dialogs.ConfirmCalls);
        Assert.Equal(0, dialogs.UpdateChecks);
        dialogs.Confirm.SetResult(false);
        await first;
        Assert.Equal(1, dialogs.UpdateChecks);
    }

    private sealed class StartupDialogs : IDialogService
    {
        public TaskCompletionSource<bool> Confirm { get; } = new();
        public int ConfirmCalls { get; private set; }
        public int UpdateChecks { get; private set; }
        public int Messages { get; private set; }
        public Task<bool> ConfirmAsync(string title, string message, string primaryButtonText, string closeButtonText, bool isDestructive = false)
        { ConfirmCalls++; return Confirm.Task; }
        public Task CheckForAppUpdatesOnStartupAsync() { UpdateChecks++; return Task.CompletedTask; }
        public Task ShowAppUpdatesAsync() => Task.CompletedTask;
        public Task ShowLicenseAsync() => Task.CompletedTask;
        public Task<PackageVersionTarget?> SelectVersionAsync(string appTitle, IReadOnlyList<Raven.Models.VersionChoice> choices, PackageVersionTarget? selected) =>
            Task.FromResult<PackageVersionTarget?>(null);
        public Task ShowMessageAsync(string title, string message) { Messages++; return Task.CompletedTask; }
        public Task ShowInstallErrorAsync(Exception error) => Task.CompletedTask;
        public Task<bool> AskDownloadRetryAsync(Exception error) => Task.FromResult(false);
        public Task<PackageInstallOptions?> AskInstallRetryAsync(Exception error, PackageInstallOptions current) => Task.FromResult<PackageInstallOptions?>(null);
    }
}
