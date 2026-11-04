using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Raven.Hosting;

namespace Raven;

public static partial class Program
{
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(nint window, string text, string caption, uint type);

    private static readonly ConcurrentQueue<AppActivationArguments> Activations = new();
    private static DispatcherQueue? _dispatcher;
    private static App? _application;

    [STAThread]
    private static void Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();

        // Background updates bypass the PID wait and both UI single-instance checks.
        var launch = LaunchArgs.Parse(args);
        if (launch.BackgroundUpdate)
        {
            BackgroundUpdate.Run();
            return;
        }

        if (launch.WaitForPid is { } pid)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                process.WaitForExit(10000);
            }
            catch
            {
                // Ignore, process might have already exited.
            }
        }

        // Let AppInstance redirect launches that share its application identity.
        if (DecideRedirection())
            return;

        // Different unpackaged copies can have separate AppInstance registrations.
        using var instanceGuard = UiInstanceGuard.TryAcquire();
        if (instanceGuard is null)
        {
            _ = MessageBoxW(
                0,
                "Another instance of Raven is already running.\nPlease close it before launching this one.",
                "Raven",
                0x00000030); // MB_OK | MB_ICONWARNING, matching the original duplicate-launch warning.
            return;
        }

        try
        {
            Application.Start(_ =>
            {
                _dispatcher = DispatcherQueue.GetForCurrentThread();
                SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(_dispatcher));
                _application = new App();
                DispatchActivations();
            });
        }
        finally
        {
            try
            {
                _application?.ShutdownTask.GetAwaiter().GetResult();
                _application?.Host.Dispose();
            }
            finally
            {
                Serilog.Log.CloseAndFlush();
            }
        }
    }

    /// <summary>Redirects before starting the UI while keeping the STA responsive.</summary>
    private static bool DecideRedirection()
    {
        var keyInstance = AppInstance.FindOrRegisterForKey("raven_main_instance");
        if (!keyInstance.IsCurrent)
        {
            var activationArgs = AppInstance.GetCurrent().GetActivatedEventArgs();
            ActivationRedirector.RedirectAndWait(() => keyInstance.RedirectActivationToAsync(activationArgs).AsTask());
            return true;
        }

        keyInstance.Activated += OnActivated;
        return false;
    }

    private static void OnActivated(object? sender, AppActivationArguments args)
    {
        Activations.Enqueue(args);
        _ = Volatile.Read(ref _dispatcher)?.TryEnqueue(DispatchActivations);
    }

    private static void DispatchActivations()
    {
        if (_application is null)
            return;

        while (Activations.TryDequeue(out var args))
            _application.HandleActivation(args);
    }
}
