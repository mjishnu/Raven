using Raven.Contracts.Services;

namespace Raven.Tests.AppAdapters;

/// <summary>
/// Pauses one batch completion after its product claim is released and before UI completion is queued.
/// The worker disposes its job source in that interval, so its real token identifies the boundary
/// without depending on private method names or compiler-generated callback names.
/// </summary>
internal sealed class BatchCompletionDispatcher(Func<CancellationToken> jobToken) : IUiDispatcher, IDisposable
{
    private int _held;
    public TestUiDispatcher Inner { get; } = new();
    public TaskCompletionSource CompletionEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ManualResetEventSlim ReleaseCompletion { get; } = new();

    public void RunOnUIThread(Action action)
    {
        if (!Inner.HasThreadAccess && Volatile.Read(ref _held) == 0 && SourceIsDisposed(jobToken())
            && Interlocked.CompareExchange(ref _held, 1, 0) == 0)
        {
            CompletionEntered.TrySetResult();
            if (!ReleaseCompletion.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken))
                throw new TimeoutException("Batch completion scheduling gate was not released.");
        }
        Inner.RunOnUIThread(action);
    }

    private static bool SourceIsDisposed(CancellationToken token)
    {
        if (!token.CanBeCanceled)
            return false; // The resolver has not received the first job's token yet.
        try
        {
            // Cancellation alone is too early. This documented API throws once the source is
            // disposed. Any handle it creates belongs to the source and is closed by its disposal.
            _ = token.WaitHandle;
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    public void Dispose() => ReleaseCompletion.Dispose();
}
