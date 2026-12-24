using Raven.Services;
using Raven.Helpers;

namespace Raven.Tests.AppAdapters;

public class DialogCoordinatorTests
{
    [Fact]
    public async Task DialogsDoNotOverlap_AndFailureReleasesTheNextDialog()
    {
        using var queue = new DialogCoordinator();
        var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = false;
        var one = queue.RunAsync(() => first.Task);
        var two = queue.RunAsync(() => { started = true; return Task.FromResult(2); });
        Assert.False(started);
        first.SetException(new InvalidOperationException("closed with error"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => one);
        Assert.Equal(2, await two);
    }

    [Fact]
    public async Task FireAndForgetFailure_IsObservedAndLogged()
    {
        var logger = new ListLogger<object>();
        var error = new IOException("dialog failure");
        await Task.FromException(error).RunAndLog(logger, "retry prompt");
        Assert.Single(logger.Entries);
    }
}
