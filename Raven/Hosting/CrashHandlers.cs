using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;

namespace Raven.Hosting;

public static class CrashHandlers
{
    public static void Install(ILogger logger, Application application)
    {
        application.UnhandledException += OnUiException;
        InstallProcessHandlers(logger);

        void OnUiException(
            object sender,
            Microsoft.UI.Xaml.UnhandledExceptionEventArgs e
        )
        {
            logger.LogError(e.Exception, "Unhandled UI exception");

            Debug.WriteLine($"[App] UNHANDLED EXCEPTION: {e.Exception?.GetType().FullName}");
            Debug.WriteLine($"[App] Message   : {e.Exception?.Message}");
            Debug.WriteLine($"[App] Inner     : {e.Exception?.InnerException?.Message}");
            Debug.WriteLine($"[App] StackTrace:\n{e.Exception?.StackTrace}");
        }
    }

    /// <summary>The handlers every launch mode needs: those for the process, not for a window.</summary>
    public static void InstallProcessHandlers(ILogger logger)
    {
        AppDomain.CurrentDomain.UnhandledException += OnDomainException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        void OnDomainException(object? sender, System.UnhandledExceptionEventArgs e)
        {
            logger.LogCritical(e.ExceptionObject as Exception, "Unhandled domain exception");
        }

        void OnUnobservedTaskException(
            object? sender,
            UnobservedTaskExceptionEventArgs e
        )
        {
            logger.LogError(e.Exception, "Unobserved task exception");
            e.SetObserved();
        }
    }
}
