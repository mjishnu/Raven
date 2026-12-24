using Microsoft.Extensions.Logging.Abstractions;
using Raven.Core.AutoUpdate;
using Raven.Core.Jobs;
using Raven.Core.Persistence;
using Raven.Services;
using Raven.Tests.Settings;
using StoreListings.Library;

namespace Raven.Tests.AppAdapters;

public sealed class AutoUpdatePassHostTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "raven-pass-host-" + Guid.NewGuid().ToString("N"));
    private readonly MemorySettingsStore _settings = new();
    private readonly List<ToastContent> _shown = [];
    private readonly NotificationSettingsService _notifications = new(new MemorySettingsStore());
    private int _checks;
    private int _jobs;

    public AutoUpdatePassHostTests() =>
        _settings.Values[RavenSettings.AutoUpdate.Key] = new AutoUpdateSettings { Enabled = true };

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    /// <summary>Holds the update check until completed.</summary>
    private TaskCompletionSource? CheckGate { get; set; }

    /// <summary>Holds each job until completed.</summary>
    private TaskCompletionSource? JobGate { get; set; }

    private bool WindowVisible { get; set; } = true;

    private static AvailableUpdate Update(string id) =>
        new($"{id}_pfn", id, $"App {id}", null, "Contoso", "1.0.0.0", "2.0.0.0", null, false, "x64", false);

    private async Task<AutoUpdatePassHost> CreateHostAsync()
    {
        var locale = new LocaleService(_settings, new RecordingLanguageOverride());
        await locale.InitializeAsync();
        var paths = new RavenPaths(Path.Combine(_root, "Data"), Path.Combine(_root, "Temp"));
        var runner = new AutoUpdateRunner(_settings, locale, new IdleConditions(), CheckAsync, new FakeJobs(this),
            new AutoUpdateHandoverStore(paths, TimeProvider.System), () => new MemoryHistoryStore(), TimeProvider.System,
            NullLogger<AutoUpdateRunner>.Instance);
        return new AutoUpdatePassHost(runner, _shown.Add, TestLocalizer.Instance, () => WindowVisible, _notifications,
            NullLogger<AutoUpdatePassHost>.Instance);
    }

    private async Task<UpdateCheckResult> CheckAsync(Market market, Lang language, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _checks);
        if (CheckGate is { } gate)
            await gate.Task.WaitAsync(cancellationToken);
        return new([Update("A")], 0, 1);
    }

    private async Task<AutoUpdateJobResult> JobAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _jobs);
        if (JobGate is { } gate)
            await gate.Task.WaitAsync(cancellationToken);
        return new(new(PackageJobOutcome.Completed, PackageJobStage.Install, InstallOutcome: InstallOutcome.Registered));
    }

    private static AutoUpdateHandover Handover(params string[] ids) =>
        new(DateTimeOffset.UtcNow, [.. ids.Select(Update)], [], [], [], 0, []);

    [Fact]
    public async Task PassRequested_RunsOnePass()
    {
        using var host = await CreateHostAsync();
        using var passRequested = new AutoResetEvent(false);
        var states = new List<bool>();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.RunningChanged += (_, _) =>
        {
            lock (states)
            {
                states.Add(host.IsRunning);
                if (!host.IsRunning)
                    finished.TrySetResult();
            }
        };

        host.Listen(passRequested);
        passRequested.Set();
        await finished.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.Equal([true, false], states);
        Assert.Equal(1, _checks);
        Assert.Equal(1, _jobs);
    }

    [Fact]
    public async Task SecondRequestWhileRunning_IsIgnored()
    {
        CheckGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = await CreateHostAsync();

        var first = host.RunPassAsync();
        Assert.True(host.IsRunning);
        await host.RunPassAsync().WaitAsync(Wait, TestContext.Current.CancellationToken);
        CheckGate.SetResult();
        await first.WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.False(host.IsRunning);
        Assert.Equal(1, _checks);
        Assert.Equal(1, _jobs);
    }

    [Fact]
    public async Task PassRequestWhileResuming_IsIgnored()
    {
        JobGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = await CreateHostAsync();

        var resume = host.ResumeAsync(Handover("A"));
        Assert.True(host.IsRunning);
        await host.RunPassAsync().WaitAsync(Wait, TestContext.Current.CancellationToken);
        JobGate.SetResult();
        await resume.WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.Equal(0, _checks);
        Assert.Equal(1, _jobs);
    }

    [Fact]
    public async Task Cancel_EndsTheRunningPass()
    {
        CheckGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = await CreateHostAsync();

        var pass = host.RunPassAsync();
        host.Cancel();
        await pass.WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.False(host.IsRunning);
        Assert.Equal(0, _jobs);
    }

    [Fact]
    public async Task StopListening_RunsNoFurtherPass()
    {
        using var host = await CreateHostAsync();
        using var passRequested = new AutoResetEvent(false);
        var started = 0;
        host.RunningChanged += (_, _) => Interlocked.Increment(ref started);

        host.Listen(passRequested);
        host.StopListening();
        passRequested.Set();
        await host.RunPassAsync().WaitAsync(Wait, TestContext.Current.CancellationToken);
        await host.ResumeAsync(Handover("A")).WaitAsync(Wait, TestContext.Current.CancellationToken);

        // Still set: nothing waits on the auto-reset event any more.
        Assert.True(passRequested.WaitOne(0));
        Assert.Equal(0, started);
        Assert.Equal(0, _checks);
        Assert.Equal(0, _jobs);
    }

    [Fact]
    public async Task Toast_OnlyWhenWindowHiddenAndWanted()
    {
        using var host = await CreateHostAsync();

        await host.RunPassAsync();
        Assert.Empty(_shown);

        WindowVisible = false;
        await host.RunPassAsync();
        var toast = Assert.Single(_shown);
        Assert.Equal("AutoUpdate_NotificationUpdatedTitle", toast.Title);

        await host.ResumeAsync(Handover("A"));
        Assert.Equal(2, _shown.Count);

        await _notifications.UpdateAsync(s => s with { AutomaticUpdates = false });
        await host.RunPassAsync();
        Assert.Equal(2, _shown.Count);
    }

    private sealed class IdleConditions : IDeviceConditions
    {
        public bool IsOnMeteredConnection() => false;

        public bool IsBatterySaverOn() => false;
    }

    private sealed class MemoryHistoryStore : IPersistentListStore<AutoUpdateRunSummary>
    {
        public Task<List<AutoUpdateRunSummary>> LoadAsync() => Task.FromResult(new List<AutoUpdateRunSummary>());

        public Task SaveAsync(List<AutoUpdateRunSummary> items) => Task.CompletedTask;
    }

    private sealed class FakeJobs(AutoUpdatePassHostTests owner) : IAutoUpdateJobs
    {
        public Task<AutoUpdateJobResult> RunAsync(PackageJobRequest request, CancellationToken cancellationToken) =>
            owner.JobAsync(cancellationToken);

        public void Discard(string productId)
        {
        }
    }
}
