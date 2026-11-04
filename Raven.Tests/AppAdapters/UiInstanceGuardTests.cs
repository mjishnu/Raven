using System.Runtime.ExceptionServices;
using Raven.Hosting;

namespace Raven.Tests.AppAdapters;

public sealed class UiInstanceGuardTests
{
    private static string UniqueName() => @"Local\Raven.UiInstanceGuard.Tests." + Guid.NewGuid().ToString("N");

    [Fact]
    public void WhileOwned_AnotherThreadCannotAcquireTheSameGuard()
    {
        var name = UniqueName();
        using var owner = UiInstanceGuard.TryAcquire(name);
        Assert.NotNull(owner);

        OnAnotherThread(() =>
        {
            using var duplicate = UiInstanceGuard.TryAcquire(name);
            Assert.Null(duplicate);
        });
    }

    [Fact]
    public void Disposal_AllowsAnotherThreadToAcquireTheSameGuard()
    {
        var name = UniqueName();
        var owner = UiInstanceGuard.TryAcquire(name);
        Assert.NotNull(owner);
        owner.Dispose();
        owner.Dispose();

        OnAnotherThread(() =>
        {
            using var next = UiInstanceGuard.TryAcquire(name);
            Assert.NotNull(next);
        });
    }

    [Fact]
    public void AbandonedOwnership_IsRecoveredAndHeldUntilDisposal()
    {
        var name = UniqueName();
        using var abandoned = new Mutex(initiallyOwned: false, name);
        OnAnotherThread(() => Assert.True(abandoned.WaitOne(0)));

        using var recovered = UiInstanceGuard.TryAcquire(name);
        Assert.NotNull(recovered);
        OnAnotherThread(() =>
        {
            using var duplicate = UiInstanceGuard.TryAcquire(name);
            Assert.Null(duplicate);
        });
    }

    private static void OnAnotherThread(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception error) { failure = error; }
        }) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "The guard operation did not finish.");
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
