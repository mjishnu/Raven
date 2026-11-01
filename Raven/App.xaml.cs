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
using Raven.Hosting;
using Raven.Helpers;
using Raven.Services;
using Raven.Views;

namespace Raven;

public partial class App : Application
{
    public IHost Host
    {
        get;
    }

    private readonly ILogger<App> _logger;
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
        if (MainWindow is null)
            return; // OnLaunched will activate the window once startup is ready.

        WindowExtensions.Restore(MainWindow);
        WindowExtensions.SetForegroundWindow(MainWindow);
    }

    protected async override void OnLaunched(LaunchActivatedEventArgs args)
    {
        base.OnLaunched(args);

        MainWindow = new MainWindow();
        MainWindow.Closed += async (_, _) =>
        {
            ShutdownTask = Host.Services.GetRequiredService<DownloadManagerService>().FlushAsync().RunAndLog(_logger, "Close flush");
            await ShutdownTask;
        };

        LogStartupDetails();

        // Before anything goes online.
        await Host.Services.GetRequiredService<IProxyService>().InitializeAsync();

        // Start loading persisted downloads before the first page needs them.
        await Host.Services.GetRequiredService<DownloadManagerService>().InitializeAsync();

        var theme = Host.Services.GetRequiredService<IThemeSelectorService>();
        await theme.InitializeAsync();
        await Host.Services.GetRequiredService<ILocaleService>().InitializeAsync();
        await Host.Services.GetRequiredService<IArchitectureSelectorService>().InitializeAsync();

        var shell = Host.Services.GetRequiredService<ShellPage>();
        shell.Loaded += OnShellLoaded;
        MainWindow.Content = shell;
        Host.Services.GetRequiredService<INavigationService>()
            .NavigateTo(PageKeys.Home, args.Arguments);
        MainWindow.Activate();
        await theme.SetRequestedThemeAsync();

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
