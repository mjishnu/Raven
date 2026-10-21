using Raven.Contracts.Services;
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
        public GitHubReleaseInfo Result { get; init; } = Release();
        public Task<GitHubReleaseInfo> GetLatestAsync(CancellationToken cancellationToken)
        {
            Checks++;
            return Failure is null ? Task.FromResult(Result) : Task.FromException<GitHubReleaseInfo>(Failure);
        }
        public Task StartUpdateAsync(GitHubReleaseInfo release, IProgress<double>? progress, CancellationToken cancellationToken) =>
            Task.Delay(Timeout.Infinite, cancellationToken);
    }

    private sealed class Lifetime : IAppLifetime
    {
        public Task ExitAsync() => Task.CompletedTask;
        public Task RestartAsync() => Task.CompletedTask;
    }

    [Fact]
    public async Task UnsupportedLocation_ShowsManualGuidance()
    {
        using var model = new UpdateDialogViewModel(new Updater { IsUnsupportedLocation = true }, new Lifetime(), TestLocalizer.Instance,
            new MemorySettingsStore(), Microsoft.Extensions.Logging.Abstractions.NullLogger<UpdateDialogViewModel>.Instance);
        await model.PrepareAsync(Release());
        Assert.Equal("Settings_UpdaterUnsupportedLocationContent", model.Message);
        Assert.Equal("Settings_AppUpdatesButton/Content", model.PrimaryText);
    }

    [Fact]
    public async Task WinGetManagedUpdate_ShowsInstructions_AndNeverOffersTheSelfUpdateAction()
    {
        using var model = new UpdateDialogViewModel(new Updater { IsWinGetManaged = true }, new Lifetime(), TestLocalizer.Instance, new MemorySettingsStore(),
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
        using var model = new UpdateDialogViewModel(updater, new Lifetime(), TestLocalizer.Instance, new MemorySettingsStore(), Microsoft.Extensions.Logging.Abstractions.NullLogger<UpdateDialogViewModel>.Instance);
        await model.PrepareAsync();
        Assert.Equal(UpdateDialogState.UpToDate, model.State);
        Assert.Equal(1, updater.Checks);
    }

    [Fact]
    public async Task PrefetchedRelease_UsesTheSameFlowWithoutAnotherCheck()
    {
        var updater = new Updater();
        using var model = new UpdateDialogViewModel(updater, new Lifetime(), TestLocalizer.Instance, new MemorySettingsStore(), Microsoft.Extensions.Logging.Abstractions.NullLogger<UpdateDialogViewModel>.Instance);
        await model.PrepareAsync(Release());
        Assert.Equal(UpdateDialogState.Available, model.State);
        Assert.Equal(0, updater.Checks);
    }
    [Fact]
    public async Task CancelDownload_ReturnsToAvailable_WithoutExiting()
    {
        using var model = new UpdateDialogViewModel(new Updater(), new Lifetime(), TestLocalizer.Instance, new MemorySettingsStore(),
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
            new Lifetime(), TestLocalizer.Instance, new MemorySettingsStore(), Microsoft.Extensions.Logging.Abstractions.NullLogger<UpdateDialogViewModel>.Instance);
        await model.PrepareAsync();
        Assert.Equal(UpdateDialogState.Error, model.State);
        Assert.True(model.PrimaryActionCommand.CanExecute(null));
    }

    [Fact]
    public async Task StartupPreference_LoadsWithTheDialogAndSavesWhenChanged()
    {
        var settings = new MemorySettingsStore();
        settings.Values[RavenSettings.CheckForAppUpdatesOnStartup.Key] = false;
        using var model = new UpdateDialogViewModel(new Updater(), new Lifetime(), TestLocalizer.Instance, settings,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<UpdateDialogViewModel>.Instance);
        await model.PrepareAsync(Release());
        Assert.False(model.CheckOnStartup);
        model.CheckOnStartup = true;
        Assert.Equal(true, settings.Values[RavenSettings.CheckForAppUpdatesOnStartup.Key]);
    }
}
