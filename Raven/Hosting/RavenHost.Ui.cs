using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Raven.Contracts.Services;
using Raven.Core.AutoUpdate;
using Raven.Core.Persistence;
using Raven.Services;
using Raven.ViewModels;
using Raven.Views;
using Serilog;
using StoreListings.Library;

namespace Raven.Hosting;

public static partial class RavenHost
{
    // Called from App's constructor on the UI thread. Never build this host on Task.Run.
    public static IHost BuildUi(DispatcherQueue dispatcher)
    {
        var paths = new RavenPaths();
        var builder = CreateBuilder(paths);
        builder.Services.AddSerilog((_, configuration) => RavenLogging.Configure(configuration, paths, "UI"));
        builder.Services.AddRavenUi(dispatcher, paths);
        return builder.Build();
    }

    private static IServiceCollection AddRavenUi(this IServiceCollection services, DispatcherQueue dispatcher, RavenPaths paths)
    {
        services.AddRavenOwner(new UiDispatcher(dispatcher), paths);
        services.AddSingleton<BatchUpdateService>();

        services.AddSingleton(sp => new AutoUpdateScheduler(
            Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Raven.exe"),
            sp.GetRequiredService<ILogger<AutoUpdateScheduler>>()));
        services.AddSingleton<AutoUpdateService>();
        // The pass host's runner writes history; Settings only reads it, from a fresh store per load.
        services.AddSingleton<Func<IPersistentListStore<AutoUpdateRunSummary>>>(() =>
            new PersistentListStore<AutoUpdateRunSummary>(paths.AutoUpdateHistoryFile, AutoUpdateRunSummary.JsonTypeInfo, readOnly: true));

        // Services
        services.AddSingleton<IThemeSelectorService, ThemeSelectorService>();
        services.AddSingleton<StartupTasks>();
        services.AddSingleton<DialogCoordinator>();
        services.AddSingleton<IWindowProvider>(new WindowProvider(() => App.MainWindow));
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<ILanguageOverride, LanguageOverride>();
        services.AddSingleton<IPackageRegistrationState, PackageRegistrationState>();
        services.AddSingleton<NavigationViewService>();
        services.AddSingleton<INavigationViewService>(sp => sp.GetRequiredService<NavigationViewService>());

        services.AddSingleton<PageService>();
        services.AddSingleton<NavigationService>();
        services.AddSingleton<INavigationService>(sp => sp.GetRequiredService<NavigationService>());

        // The shell is resolved from DI; other pages are created by Frame.Navigate
        // and get their view model from App.GetService.
        services.AddTransient<ShellPage>();
        services.AddTransient<ShellViewModel>();

        // Per page instance: state that belongs to one visit.
        services.AddTransient<AppViewModel>();
        services.AddTransient<BundlesViewModel>();
        // One settings session owns edits and reset admission across page navigation.
        services.AddSingleton<SettingsViewModel>();
        services.AddTransient<AppearanceSettingsViewModel>();
        services.AddTransient<StoreSettingsViewModel>();
        services.AddTransient<NotificationSettingsViewModel>();
        services.AddTransient<ProxySettingsViewModel>();
        services.AddTransient<ArchitectureSettingsViewModel>();
        services.AddTransient<StorageSettingsViewModel>();

        // Singletons: state (and running work) that survives navigating away.
        // Both the app page and Settings edit the same automatic-update preferences.
        services.AddSingleton<AutoUpdateSettingsViewModel>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<SearchViewModel>();
        services.AddSingleton<AdvancedSearchViewModel>();
        services.AddSingleton<DownloadsViewModel>();
        services.AddSingleton<InstallationsViewModel>();
        services.AddSingleton<UpdatesViewModel>();

        services.AddSingleton<ILocalizer, ResourceLocalizer>();
        services.AddSingleton<AppNotifications>();
        services.AddSingleton<Action<ToastContent>>(sp => sp.GetRequiredService<AppNotifications>().Show);
        services.AddSingleton(sp => new AutoUpdatePassHost(
            sp.GetRequiredService<AutoUpdateRunner>(),
            sp.GetRequiredService<Action<ToastContent>>(),
            sp.GetRequiredService<ILocalizer>(),
            () => ((MainWindow)App.MainWindow).IsShown,
            sp.GetRequiredService<NotificationSettingsService>(),
            sp.GetRequiredService<ILogger<AutoUpdatePassHost>>()));
        services.AddSingleton<BackgroundWork>();
        services.AddSingleton(sp => new AppShutdownService(
            // Resolve lazily: Settings contains StoreSettings, which itself uses IAppLifetime.
            () => [.. sp.GetRequiredService<SettingsViewModel>().PendingSaves,
                sp.GetRequiredService<UpdateDialogViewModel>().PendingPreferenceSave],
            sp.GetRequiredService<DownloadManagerService>().FlushAsync,
            enabled => ((MainWindow)App.MainWindow).SetInputEnabled(enabled),
            () => sp.GetRequiredService<SettingsViewModel>().Storage.ResetAppCommand.IsRunning,
            // Cancels a pass that started just before the close, too.
            () =>
            {
                var passes = sp.GetRequiredService<AutoUpdatePassHost>();
                passes.StopListening();
                passes.Cancel();
            }));
        services.AddSingleton<IAppLifetime, AppLifetime>();
        services.AddSingleton(new SelfUpdateOptions
        {
            CurrentVersion = typeof(App).Assembly.GetName().Version,
            InformationalVersion = typeof(App).Assembly.GetCustomAttributes<AssemblyInformationalVersionAttribute>()
                .FirstOrDefault()?.InformationalVersion ?? string.Empty,
        });
        services.AddSingleton(_ => new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            Proxy = ProxyManager.SharedProxy,
        }));
        services.AddSingleton<GitHubUpdaterService>();
        services.AddSingleton<SelfUpdateMaintenance>();
        services.AddSingleton<IAppUpdater, AppUpdater>();
        services.AddSingleton<AppUpdateService>();
        services.AddSingleton<UpdateDialogViewModel>();
        return services;
    } 

}
