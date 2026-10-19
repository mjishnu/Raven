using Raven.Core.Platform;

namespace Raven.Core.Updates;

/// <summary>An exclusive process-spanning lease without mutex thread affinity.</summary>
public sealed class UpdateSessionLock(RavenPaths paths, TimeProvider timeProvider)
{
    public async Task<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(paths.ApplicationDataDirectory);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new Lease(new FileStream(paths.UpdateSessionLockFile, FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose));
            }
            catch (IOException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private sealed partial class Lease(FileStream stream) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await stream.DisposeAsync().ConfigureAwait(false);
    }
}
