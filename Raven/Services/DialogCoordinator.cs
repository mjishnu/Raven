namespace Raven.Services;

public sealed partial class DialogCoordinator : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<T> RunAsync<T>(Func<Task<T>> show)
    {
        await _gate.WaitAsync();
        try { return await show(); }
        finally { _gate.Release(); }
    }
    public void Dispose() => _gate.Dispose();
}
