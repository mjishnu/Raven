using System.Runtime.InteropServices;
using Raven.Hosting;

namespace Raven.Tests.AppAdapters;

public partial class ActivationRedirectorTests
{
    [Fact]
    public async Task StaWait_PumpsMessagesWhileRedirectionRunsOnAnotherThread()
    {
        await OnStaThread(() =>
        {
            var hwnd = CreateWindowExW(0, "STATIC", "redirect test", 0, 0, 0, 0, 0, new nint(-3), 0, 0, 0);
            Assert.NotEqual(nint.Zero, hwnd);
            var caller = Environment.CurrentManagedThreadId;
            try
            {
                ActivationRedirector.RedirectAndWait(async () =>
                {
                    Assert.NotEqual(caller, Environment.CurrentManagedThreadId);
                    await Task.Yield();
                    Assert.NotEqual(caller, Environment.CurrentManagedThreadId);
                    var sent = SendMessageTimeoutW(hwnd, 0x000E, 0, 0, 2, 1000, out var length);
                    Assert.NotEqual(nint.Zero, sent);
                    Assert.Equal((nuint)"redirect test".Length, length);
                });
            }
            finally
            {
                _ = DestroyWindow(hwnd);
            }
        });
    }

    [Fact]
    public async Task RedirectionFailure_IsRethrownOnTheCaller()
    {
        await OnStaThread(() =>
        {
            var expected = new InvalidOperationException("redirection failed");
            var actual = Assert.Throws<InvalidOperationException>(() =>
                ActivationRedirector.RedirectAndWait(() => Task.FromException(expected)));
            Assert.Same(expected, actual);
        });
    }

    private static async Task OnStaThread(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var initialized = CoInitializeEx(0, 2);
            try
            {
                Marshal.ThrowExceptionForHR(initialized);
                action();
                completion.SetResult();
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
            finally
            {
                if (initialized >= 0)
                    CoUninitialize();
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint flags);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowExW(uint extendedStyle, string className, string windowName,
        uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial nint SendMessageTimeoutW(nint hwnd, uint message, nuint wParam, nint lParam,
        uint flags, uint timeout, out nuint result);
}
