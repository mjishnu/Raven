using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Raven.Contracts.Services;
using Raven.Core.AutoUpdate;
using Raven.Hosting;
using Raven.Helpers;
using Raven.Services;
using Raven.ViewModels;
using Raven.Views;

namespace Raven;

public partial class App : Application
{
    public IHost Host
    {
        get;
    }

    private readonly ILogger<App> _logger;
    private readonly StartupNotification _startupNotification;
    private bool _closePrepared;
    public Task ShutdownTask { get; private set; } = Task.CompletedTask;

    public static IServiceProvider? Services
    {
        get; private set;
    }

    public static WindowEx MainWindow { get; private set; } = null!;

    public static T GetService<T>()
        where T : class
    {
        if (Services is null)
        {
            throw new InvalidOperationException("The application services have not been initialized yet.");
        }

        if (Services.GetService(typeof(T)) is not T service)
        {
            throw new ArgumentException(
                $"{typeof(T)} needs to be registered in RavenHost."
            );
        }

        return service;
    }

    public App()
    {
        _startupNotification = new StartupNotification(OpenUpdatesFromNotification);
        InitializeComponent();

        Host = RavenHost.BuildUi(DispatcherQueue.GetForCurrentThread());
        Services = Host.Services;
        _logger = Host.Services.GetRequiredService<ILogger<App>>();

        CrashHandlers.Install(_logger, this);
    }

    internal void HandleActivation(AppActivationArguments args)
    {
        if (_logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("Activation redirected | Kind={ActivationKind}", args.Kind);
        if (args.Kind == ExtendedActivationKind.AppNotification)
            _startupNotification.Request();
        else if (MainWindow is not null)
            BringToFront();
    }

    /// <summary>A click on a background-update notification: show Updates and look for updates now.</summary>
    private void OpenUpdatesFromNotification()
    {
        BringToFront();
        Host.Services.GetRequiredService<INavigationService>().NavigateTo(PageKeys.Updates);
        // Ignored while a check or an update is already running.
        Host.Services.GetRequiredService<UpdatesViewModel>().CheckForUpdatesCommand.Execute(null);
    }

    private static void BringToFront()
    {
        WindowExtensions.Restore(MainWindow);
        WindowExtensions.SetForegroundWindow(MainWindow);
    }

    protected async override void OnLaunched(LaunchActivatedEventArgs args)
    {
        base.OnLaunched(args);

        MainWindow = new MainWindow();
        var shutdown = Host.Services.GetRequiredService<AppShutdownService>();
        MainWindow.AppWindow.Closing += (_, args) =>
        {
            if (_closePrepared)
                return;

            // Closed is too late to await preference continuations that need the UI dispatcher.
            args.Cancel = true;
            if (shutdown.IsClosing)
                return;

            ShutdownTask = shutdown.CloseWindowAsync(() =>
            {
                _closePrepared = true;
                MainWindow.Close();
            }).RunAndLog(_logger, "Close flush");
        };
        MainWindow.Closed += (_, _) => Host.Services.GetRequiredService<AppNotifications>().Unregister();

        LogStartupDetails();

        // Before anything goes online.
        await Host.Services.GetRequiredService<IProxyService>().InitializeAsync();

        // Start loading persisted downloads before the first page needs them.
        await Host.Services.GetRequiredService<DownloadManagerService>().InitializeAsync();

        var theme = Host.Services.GetRequiredService<IThemeSelectorService>();
        await theme.InitializeAsync();
        await Host.Services.GetRequiredService<ILocaleService>().InitializeAsync();
        await Host.Services.GetRequiredService<IArchitectureSelectorService>().InitializeAsync();
        await Host.Services.GetRequiredService<AutoUpdateService>().InitializeAsync();

        var shell = Host.Services.GetRequiredService<ShellPage>();
        shell.Loaded += OnShellLoaded;
        MainWindow.Content = shell;
        Host.Services.GetRequiredService<INavigationService>()
            .NavigateTo(PageKeys.Home, args.Arguments);

        // A click on a background-update notification reaches a running Raven as NotificationInvoked. The
        // click that launched Raven is reported as NotificationInvoked or as an AppNotification activation,
        // and only after the registration, so both are handled; opening Updates twice is harmless. The
        // handler runs on a thread-pool thread, so it must not read the window's dispatcher itself.
        var dispatcher = MainWindow.DispatcherQueue;
        Host.Services.GetRequiredService<AppNotifications>()
            .RegisterForUi(() => dispatcher.TryEnqueue(_startupNotification.Request));
        if (AppInstance.GetCurrent().GetActivatedEventArgs().Kind == ExtendedActivationKind.AppNotification)
            _startupNotification.Request();
        MainWindow.Activate();
        await theme.SetRequestedThemeAsync();
        // No startup navigation may overwrite notification intent after this point.
        _startupNotification.CompleteStartup();
    }

    private void OnShellLoaded(object sender, RoutedEventArgs args)
    {
        ((ShellPage)sender).Loaded -= OnShellLoaded;
        _ = Host.Services.GetRequiredService<StartupTasks>().InitializeAsync().RunAndLog(_logger, "Startup tasks");
    }

    private void LogStartupDetails()
    {
        try
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                var assemblyVersion = Assembly.GetExecutingAssembly().GetName().Version;
                var osVersion = SystemInfo.GetExactWindowsVersion();

                _logger.LogInformation(
                    "Startup | AppVersion={AppVersion} | Runtime={Runtime} | OS={OSVersion} | Arch={Architecture} | BaseDir={BaseDir} | LogsDir={LogsDir}",
                    assemblyVersion?.ToString() ?? "unknown",
                    RuntimeInformation.FrameworkDescription,
                    osVersion,
                    RuntimeInformation.OSArchitecture,
                    AppContext.BaseDirectory,
                    Host.Services.GetRequiredService<RavenPaths>().LogDirectory
                );
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] Failed to write startup details: {ex}");
        }
    }
}
