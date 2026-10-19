using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Raven.Hosting;

namespace Raven;

public static class Program
{
    private static readonly ConcurrentQueue<AppActivationArguments> Activations = new();
    private static DispatcherQueue? _dispatcher;
    private static App? _application;

    [STAThread]
    private static void Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();

        // Phase 4 headless launch seam: branch for --background-update here, before
        // --wait-for-pid, DecideRedirection and any UI initialization. No headless mode yet.
        var launch = LaunchArgs.Parse(args);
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

        // AppInstance owns UI single instancing; no second named mutex or MessageBox.
        if (DecideRedirection())
            return;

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
