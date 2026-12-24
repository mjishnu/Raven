using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Raven.Contracts.Services;
using Raven.Core.AutoUpdate;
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
    private readonly StartupNotification _startupNotification;
    private bool _closePrepared;
    private bool _askingToClose;
    // The window is hidden while downloads or an update pass finish; the process exits when they end.
    private bool _hiddenForWork;
    public Task ShutdownTask { get; private set; } = Task.CompletedTask;

    public static IServiceProvider? Services
    {
        get; private set;
    }

    /// <summary>The owner lock being acquired while a headless owner hands over; null when this process already owns it.</summary>
    internal static Task<OwnerGuard?>? PendingOwner { get; set; }

    /// <summary>The owner lock taken from <see cref="PendingOwner"/>; Program releases it after the app exits.</summary>
    internal static OwnerGuard? HandedOverOwner { get; private set; }

    /// <summary>The cross-process signals, kept alive by Program for the process lifetime.</summary>
    internal static OwnerSignals? OwnerSignals { get; set; }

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
        _startupNotification = new StartupNotification(OpenFromNotification);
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
        if (args.Data is AppNotificationActivatedEventArgs notification)
            _startupNotification.Request(AppNotifications.ProductId(notification));
        else if (MainWindow is not null)
            BringToFront();
    }

    /// <summary>A click on a notification: show the one app it names, or Updates.</summary>
    private void OpenFromNotification(string? productId)
    {
        BringToFront();
        var navigation = Host.Services.GetRequiredService<INavigationService>();
        if (productId is null)
            navigation.NavigateTo(PageKeys.Updates);
        else
            navigation.NavigateTo(PageKeys.App, productId);
    }

    private void BringToFront()
    {
        // Restore would show a window hidden for work that is closing now.
        if (Host.Services.GetRequiredService<AppShutdownService>().IsClosing)
            return;
        if (_hiddenForWork)
        {
            _hiddenForWork = false;
            Host.Services.GetRequiredService<BackgroundWork>().BecameIdle -= OnIdleWhileHidden;
        }
        // Also a window left hidden by a final save that failed.
        if (!MainWindow.AppWindow.IsVisible)
            MainWindow.AppWindow.Show();
        WindowExtensions.Restore(MainWindow);
        WindowExtensions.SetForegroundWindow(MainWindow);
    }

    protected async override void OnLaunched(LaunchActivatedEventArgs args)
    {
        base.OnLaunched(args);

        MainWindow = new MainWindow();
        // Before anything reads Downloads.json, which the headless owner still writes, and before the
        // close handler, whose flush would load it.
        if (PendingOwner is { } pendingOwner && !await AwaitHandoverAsync(pendingOwner))
            return;

        MainWindow.AppWindow.Closing += (sender, args) =>
        {
            if (_closePrepared)
                return;

            // Closed is too late to await preference continuations that need the UI dispatcher.
            args.Cancel = true;
            if (_askingToClose || Host.Services.GetRequiredService<AppShutdownService>().IsClosing)
                return;

            _ = OnCloseRequestedAsync().RunAndLog(_logger, "Close request");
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
        await Host.Services.GetRequiredService<NotificationSettingsService>().InitializeAsync();

        var passes = Host.Services.GetRequiredService<AutoUpdatePassHost>();
        // Any owner takes it: a launch whose wait ran out, or whose window closed during the wait, left it behind.
        if (await Host.Services.GetRequiredService<AutoUpdateHandoverStore>().TakeAsync() is { } handover)
        {
            // Before the shell shows Downloads, so the cut-off rows never read as cancelled.
            Host.Services.GetRequiredService<DownloadManagerService>()
                .MarkResuming(handover.Remaining.Select(update => update.ProductId).ToArray());
            _ = passes.ResumeAsync(handover).RunAndLog(_logger, "Resume handed-over update pass");
        }
        if (OwnerSignals is { } signals)
            passes.Listen(signals.PassRequested);

        var shell = Host.Services.GetRequiredService<ShellPage>();
        shell.Loaded += OnShellLoaded;
        MainWindow.Content = shell;
        Host.Services.GetRequiredService<INavigationService>()
            .NavigateTo(PageKeys.Home, args.Arguments);

        // A click on a notification reaches a running Raven as NotificationInvoked. The
        // click that launched Raven is reported as NotificationInvoked or as an AppNotification activation,
        // and only after the registration, so both are handled; opening the page twice is harmless. The
        // handler runs on a thread-pool thread, so it must not read the window's dispatcher itself.
        var dispatcher = MainWindow.DispatcherQueue;
        Host.Services.GetRequiredService<AppNotifications>()
            .RegisterForUi(productId => dispatcher.TryEnqueue(() => _startupNotification.Request(productId)));
        if (AppInstance.GetCurrent().GetActivatedEventArgs().Data is AppNotificationActivatedEventArgs notification)
            _startupNotification.Request(AppNotifications.ProductId(notification));
        MainWindow.Activate();
        await theme.SetRequestedThemeAsync();
        // No startup navigation may overwrite notification intent after this point.
        _startupNotification.CompleteStartup();
    }

    /// <summary>Closes at once when nothing runs; otherwise asks whether to keep working in the background.</summary>
    private async Task OnCloseRequestedAsync()
    {
        var work = Host.Services.GetRequiredService<BackgroundWork>();
        if (work.IsBusy)
        {
            // A close from the taskbar leaves a minimized window, which would hide the dialog.
            if (MainWindow.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
                WindowExtensions.Restore(MainWindow);
            // Also while cancelling: another close joins this one.
            _askingToClose = true;
            try
            {
                switch (await Host.Services.GetRequiredService<IDialogService>().AskCloseWhileBusyAsync())
                {
                    case CloseChoice.Stay:
                        return;
                    case CloseChoice.KeepInBackground:
                        HideForWork(work);
                        return;
                    case CloseChoice.CancelAndExit:
                        await work.CancelAllAsync();
                        break;
                }
            }
            finally
            {
                _askingToClose = false;
            }
        }
        _ = FlushAndExit();
    }

    private void HideForWork(BackgroundWork work)
    {
        MainWindow.AppWindow.Hide();
        if (_hiddenForWork)
            return;
        _hiddenForWork = true;
        work.BecameIdle += OnIdleWhileHidden;
        // The work may have ended while the dialog was open.
        if (!work.IsBusy)
            OnIdleWhileHidden(work, EventArgs.Empty);
    }

    private void OnIdleWhileHidden(object? sender, EventArgs args)
    {
        var work = (BackgroundWork)sender!;
        // New work started meanwhile; its end raises BecameIdle again.
        if (work.IsBusy)
            return;
        work.BecameIdle -= OnIdleWhileHidden;
        // A launch during the final flush must not show a window that is about to close.
        _hiddenForWork = false;
        _ = ExitWhileHiddenAsync().RunAndLog(_logger, "Exit while hidden");
    }

    /// <summary>
    /// When the final save fails, or a reset holds the close, the process keeps running and keeps the owner
    /// lock: show the window so the user sees it instead of an invisible process.
    /// </summary>
    private async Task ExitWhileHiddenAsync()
    {
        var shutdown = Host.Services.GetRequiredService<AppShutdownService>();
        if (shutdown.IsClosing)
            return;
        await FlushAndExit();
        if (!shutdown.IsClosing)
            BringToFront();
    }

    /// <summary>The flush-and-exit path, on the UI thread. Completes when the flush has ended; it never throws.</summary>
    private Task FlushAndExit()
    {
        var shutdown = Host.Services.GetRequiredService<AppShutdownService>();
        if (shutdown.IsClosing)
            return ShutdownTask;

        return ShutdownTask = shutdown.CloseWindowAsync(() =>
        {
            _closePrepared = true;
            MainWindow.Close();
        }).RunAndLog(_logger, "Close flush");
    }

    /// <summary>
    /// Shows the wait screen until the headless owner releases the owner lock. When it doesn't in time,
    /// tells the user and exits; this process never loaded downloads, so there is nothing to save.
    /// </summary>
    private async Task<bool> AwaitHandoverAsync(Task<OwnerGuard?> pendingOwner)
    {
        var (waitView, waitTitleBar) = HandoverWaitView.Create(Host.Services.GetRequiredService<ILocalizer>());
        MainWindow.Content = waitView;
        MainWindow.SetTitleBar(waitTitleBar);
        MainWindow.Activate();

        try
        {
            HandedOverOwner = await pendingOwner;
        }
        catch (Exception error)
        {
            // Treated like the wait running out.
            _logger.LogWarning(error, "Couldn't take the owner lock from the background update");
        }
        if (HandedOverOwner is not null)
            return true;

        _logger.LogWarning("The background update didn't hand over in time; exiting");
        try
        {
            await Host.Services.GetRequiredService<IDialogService>()
                .ShowMessageAsync(LaunchFlow.WarningCaption, LaunchFlow.DuplicateWarning);
        }
        catch (Exception error)
        {
            _logger.LogWarning(error, "Couldn't show the duplicate-instance message");
        }
        Exit();
        return false;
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
