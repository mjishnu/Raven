using System.Runtime.ExceptionServices;
using System.Security.Principal;
using Raven.Hosting;

namespace Raven.Tests.AppAdapters;

public sealed class UiInstanceGuardTests
{
    private static string UniqueName(bool global) => (global ? @"Global\" : @"Local\")
        + "Raven.UiInstanceGuard.Tests." + Guid.NewGuid().ToString("N");

    [Fact]
    public void DefaultName_SerializesTheCurrentAccountsUiAcrossSessions()
    {
        using var identity = WindowsIdentity.GetCurrent();

        Assert.StartsWith(@"Global\", UiInstanceGuard.MutexName);
        Assert.EndsWith("-" + identity.User!.Value, UiInstanceGuard.MutexName);
    }

    [Fact]
    public void DifferentAccounts_DoNotBlockEachOthersUi()
    {
        var suffix = ".Tests." + Guid.NewGuid().ToString("N");
        var first = UiInstanceGuard.GetMutexName("S-1-5-21-100-200-300-1001") + suffix;
        var second = UiInstanceGuard.GetMutexName("S-1-5-21-100-200-300-1002") + suffix;
        using var owner = UiInstanceGuard.TryAcquire(first);
        Assert.NotNull(owner);

        OnAnotherThread(() =>
        {
            using var otherAccount = UiInstanceGuard.TryAcquire(second);
            Assert.NotNull(otherAccount);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhileOwned_AnotherThreadCannotAcquireTheSameGuard(bool global)
    {
        var name = UniqueName(global);
        using var owner = UiInstanceGuard.TryAcquire(name);
        Assert.NotNull(owner);

        OnAnotherThread(() =>
        {
            using var duplicate = UiInstanceGuard.TryAcquire(name);
            Assert.Null(duplicate);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Disposal_AllowsAnotherThreadToAcquireTheSameGuard(bool global)
    {
        var name = UniqueName(global);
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

        using var recovered = UiInstanceGuard.TryAcquire(name);
        Assert.NotNull(recovered);
        OnAnotherThread(() =>
        {
            using var duplicate = UiInstanceGuard.TryAcquire(name);
            Assert.Null(duplicate);
        });
    }

    [Fact]
    public void Guard_UsesCurrentUserAccessControlsForGlobalOwnership()
    {
        var name = UniqueName(global: true);
        using var owner = UiInstanceGuard.TryAcquire(name);
        Assert.NotNull(owner);

        // Opening with CurrentUserOnly verifies the existing object's owner and access controls.
        using var observer = new Mutex(initiallyOwned: false, name, new NamedWaitHandleOptions
        {
            CurrentUserOnly = true,
            CurrentSessionOnly = false,
        });
        OnAnotherThread(() => Assert.False(observer.WaitOne(0)));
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
