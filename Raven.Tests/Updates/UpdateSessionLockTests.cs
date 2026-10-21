using Raven.Core.Platform;

namespace Raven.Tests.Updates;

public sealed class UpdateSessionLockTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "raven-session-lock-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    [Fact]
    public async Task TransientAccessDenied_IsRetriedUntilThePathIsAvailable()
    {
        var paths = new RavenPaths(_root, _root);
        Directory.CreateDirectory(paths.UpdateSessionLockFile);
        var service = new UpdateSessionLock(paths, TimeProvider.System);
        var waiting = service.AcquireAsync(TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted);
        Directory.Delete(paths.UpdateSessionLockFile);
        await using var lease = await waiting.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ExclusiveLease_SurvivesAwaitAndReleaseOnAnotherThread()
    {
        var service = new UpdateSessionLock(new RavenPaths(_root, _root), TimeProvider.System);
        var first = await service.AcquireAsync(TestContext.Current.CancellationToken);
        var second = service.AcquireAsync(TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted);
        await Task.Run(async () => await first.DisposeAsync(), TestContext.Current.CancellationToken);
        await using var lease = await second.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task WaitingForALease_IsCancellable()
    {
        var service = new UpdateSessionLock(new RavenPaths(_root, _root), TimeProvider.System);
        await using var first = await service.AcquireAsync(TestContext.Current.CancellationToken);
        using var cancel = new CancellationTokenSource();
        var second = service.AcquireAsync(cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
    }
}
