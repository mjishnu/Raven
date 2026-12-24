using System.Runtime.ExceptionServices;
using System.Security.Principal;
using Raven.Hosting;

namespace Raven.Tests.AppAdapters;

public sealed class OwnerGuardTests
{
    private static string UniqueName(bool global) => (global ? @"Global\" : @"Local\")
        + "Raven.OwnerGuard.Tests." + Guid.NewGuid().ToString("N");

    [Fact]
    public void DefaultName_SerializesTheCurrentAccountsUiAcrossSessions()
    {
        using var identity = WindowsIdentity.GetCurrent();

        Assert.StartsWith(@"Global\", OwnerGuard.MutexName);
        Assert.EndsWith("-" + identity.User!.Value, OwnerGuard.MutexName);
    }

    [Fact]
    public void DifferentAccounts_DoNotBlockEachOthersUi()
    {
        var suffix = ".Tests." + Guid.NewGuid().ToString("N");
        var first = OwnerGuard.GetMutexName("S-1-5-21-100-200-300-1001") + suffix;
        var second = OwnerGuard.GetMutexName("S-1-5-21-100-200-300-1002") + suffix;
        using var owner = OwnerGuard.TryAcquire(first);
        Assert.NotNull(owner);

        OnAnotherThread(() =>
        {
            using var otherAccount = OwnerGuard.TryAcquire(second);
            Assert.NotNull(otherAccount);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhileOwned_AnotherThreadCannotAcquireTheSameGuard(bool global)
    {
        var name = UniqueName(global);
        using var owner = OwnerGuard.TryAcquire(name);
        Assert.NotNull(owner);

        OnAnotherThread(() =>
        {
            using var duplicate = OwnerGuard.TryAcquire(name);
            Assert.Null(duplicate);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Disposal_AllowsAnotherThreadToAcquireTheSameGuard(bool global)
    {
        var name = UniqueName(global);
        var owner = OwnerGuard.TryAcquire(name);
        Assert.NotNull(owner);
        owner.Dispose();
        owner.Dispose();

        OnAnotherThread(() =>
        {
            using var next = OwnerGuard.TryAcquire(name);
            Assert.NotNull(next);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AbandonedOwnership_IsRecoveredAndHeldUntilDisposal(bool global)
    {
        var name = UniqueName(global);
        using var abandoned = new Mutex(initiallyOwned: false, name, new NamedWaitHandleOptions
        {
            CurrentUserOnly = true,
            CurrentSessionOnly = !global,
        });
        OnAnotherThread(() => Assert.True(abandoned.WaitOne(0)));

        // Windows abandons the mutex shortly after Join reports the thread finished.
        OwnerGuard? acquired = null;
        SpinWait.SpinUntil(() => (acquired = OwnerGuard.TryAcquire(name)) is not null, TimeSpan.FromSeconds(5));
        using var recovered = acquired;
        Assert.NotNull(recovered);
        OnAnotherThread(() =>
        {
            using var duplicate = OwnerGuard.TryAcquire(name);
            Assert.Null(duplicate);
        });
    }

    [Fact]
    public void Guard_UsesCurrentUserAccessControlsForGlobalOwnership()
    {
        var name = UniqueName(global: true);
        using var owner = OwnerGuard.TryAcquire(name);
        Assert.NotNull(owner);

        // Opening with CurrentUserOnly verifies the existing object's owner and access controls.
        using var observer = new Mutex(initiallyOwned: false, name, new NamedWaitHandleOptions
        {
            CurrentUserOnly = true,
            CurrentSessionOnly = false,
        });
        OnAnotherThread(() => Assert.False(observer.WaitOne(0)));
    }

    [Fact]
    public async Task AcquireAsync_AcquiresAfterHolderReleases()
    {
        var name = UniqueName(global: true);
        var holding = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            using var held = OwnerGuard.TryAcquire(name);
            Assert.NotNull(held);
            holding.Set();
            Thread.Sleep(200);
        }) { IsBackground = true };
        holder.Start();
        Assert.True(holding.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        using var guard = await OwnerGuard.AcquireAsync(name, TimeSpan.FromSeconds(2));

        Assert.NotNull(guard);
    }

    [Fact]
    public async Task AcquireAsync_TimesOut_ReturnsNull()
    {
        var name = UniqueName(global: true);
        // A mutex is released only by its owning thread, so hold it on a dedicated thread, not across the await.
        var holding = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            using var held = OwnerGuard.TryAcquire(name);
            Assert.NotNull(held);
            holding.Set();
            release.Wait();
        }) { IsBackground = true };
        holder.Start();
        Assert.True(holding.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        try
        {
            var guard = await OwnerGuard.AcquireAsync(name, TimeSpan.FromMilliseconds(300));

            Assert.Null(guard);
        }
        finally
        {
            release.Set();
            Assert.True(holder.Join(TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public async Task AcquireAsync_DisposeFromAnotherThread_ReleasesMutex()
    {
        var name = UniqueName(global: true);
        var guard = await OwnerGuard.AcquireAsync(name, TimeSpan.FromSeconds(2));
        Assert.NotNull(guard);

        guard.Dispose();

        using var next = OwnerGuard.TryAcquire(name);
        Assert.NotNull(next);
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
