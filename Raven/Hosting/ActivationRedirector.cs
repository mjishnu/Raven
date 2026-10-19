using System.Runtime.InteropServices;

namespace Raven.Hosting;

public static partial class ActivationRedirector
{
    private const uint DispatchCalls = 1;
    private const uint DispatchWindowMessages = 2;

    public static unsafe void RedirectAndWait(Func<Task> redirect)
    {
        var operation = Task.Run(redirect);
        using var completed = ((IAsyncResult)operation).AsyncWaitHandle;
        var handle = completed.SafeWaitHandle.DangerousGetHandle();
        Marshal.ThrowExceptionForHR(CoWaitForMultipleObjects(
            DispatchCalls | DispatchWindowMessages, uint.MaxValue, 1, &handle, out _));

        // The task's wait handle is signalled only after completion; this rethrows a failure
        // without blocking the STA or wrapping it in AggregateException.
        operation.GetAwaiter().GetResult();
    }

    [LibraryImport("ole32.dll")]
    private static unsafe partial int CoWaitForMultipleObjects(
        uint flags, uint timeout, uint count, nint* handles, out uint index);
}
