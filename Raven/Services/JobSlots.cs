namespace Raven.Services;

/// <summary>
/// The one limit on concurrent package jobs, shared by manual batch updates and auto-update passes.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The singleton semaphore never creates a wait handle; disposal can race slot releases at shutdown.")]
public sealed partial class JobSlots
{
    public const int Max = 5;

    private readonly SemaphoreSlim _slots = new(Max);

    /// <summary>Waits for a free slot; disposing the result releases it.</summary>
    public async Task<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Slot(_slots);
    }

    private sealed partial class Slot(SemaphoreSlim slots) : IDisposable
    {
        private SemaphoreSlim? _slots = slots;

        public void Dispose() => Interlocked.Exchange(ref _slots, null)?.Release();
    }
}
