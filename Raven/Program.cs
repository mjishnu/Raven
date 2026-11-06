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
        var launch = LaunchArgs.Parse(args);
        if (!launch.BackgroundUpdate && launch.WaitForPid is { } parent)
        {
            WaitForProcessExit(parent);
            launch = launch with { WaitForPid = null };
        }
        // A raced double-click must exit, rather than keep mapped app files alive during replacement.
        // The updater's own relaunch waits for its parent before checking maintenance again.
        if (!launch.BackgroundUpdate && Raven.Core.Updates.SelfUpdateFiles.IsUpdateActive())
            return;
        WinRT.ComWrappersSupport.InitializeComWrappers();

        using var instanceGuard = LaunchFlow.EnterUi(
            launch, BackgroundUpdate.Run, WaitForProcessExit,
            DecideRedirection, UiInstanceGuard.TryAcquire,
            () => _ = MessageBoxW(0, LaunchFlow.DuplicateWarning, LaunchFlow.WarningCaption, LaunchFlow.WarningFlags),
            Raven.Core.Updates.SelfUpdateFiles.IsUpdateActive);
        if (instanceGuard is null)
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

    private static void WaitForProcessExit(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.WaitForExit(LaunchFlow.ParentExitTimeoutMilliseconds);
        }
        catch
        {
            // The parent may already have exited, matching the original relaunch flow.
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
