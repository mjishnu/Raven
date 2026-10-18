using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Raven.Contracts.Services;
using Raven.Core.Jobs;
using Raven.Helpers;
using Raven.Models;
using Raven.Services;
using StoreListings.Library;

namespace Raven.ViewModels;

/// <summary>
/// The app page: the product's details and the install button, which runs the fetch → download →
/// install job and shows its progress. The page calls <see cref="LoadAsync"/> and
/// <see cref="Unload"/> when it is navigated to and from.
/// </summary>
public sealed partial class AppViewModel : ObservableObject
{
    private readonly StoreCatalogService _catalog;
    private readonly VersionCheckService _versionCheck;
    private readonly IInstalledPackages _installed;
    private readonly PackageJobRunner _runner;
    private readonly DownloadManagerService _downloads;
    private readonly ILocaleService _locale;
    private readonly IDialogService _dialogs;
    private readonly ILogger<AppViewModel> _logger;
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();

    // Cancels product loads and update checks when the page goes away.
    private readonly CancellationTokenSource _pageCts = new();
    private bool _unloaded;

    private AppActionState _actionState;
    private AppAction _naturalAction;
    private AppAction? _chosenAction;

    // Carried from one install retry to the next, so each retry builds on the last choice.
    private PackageInstallOptions _installOptions;

    public AppViewModel(
        StoreCatalogService catalog,
        VersionCheckService versionCheck,
        IInstalledPackages installed,
        PackageJobRunner runner,
        DownloadManagerService downloads,
        ILocaleService locale,
        IDialogService dialogs,
        ILogger<AppViewModel> logger
    )
    {
        _catalog = catalog;
        _versionCheck = versionCheck;
        _installed = installed;
        _runner = runner;
        _downloads = downloads;
        _locale = locale;
        _dialogs = dialogs;
        _logger = logger;
    }

    public AppInfo AppData { get; } = new();

    [ObservableProperty]
    public partial ProductData? Product { get; private set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsContentVisible))]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsContentVisible))]
    public partial bool IsOffline { get; private set; }

    public bool IsContentVisible => !IsLoading && !IsOffline;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(PrimaryActionText))]
    public partial AppAction PrimaryAction { get; private set; }

    public string PrimaryActionText => PrimaryAction.ToDisplayText();

    /// <summary>The alternatives in the install button's menu.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<AppAction> MenuActions { get; private set; } = [];

    /// <summary>The running job's item; while set, the progress line replaces the install button.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsBusy), nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    public partial DownloadItem? ActiveDownload { get; private set; }

    public bool IsBusy => ActiveDownload is not null;

    public bool IsIdle => ActiveDownload is null;

    // The progress line, copied from ActiveDownload on the UI thread.
    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string DetailsText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial double Progress { get; private set; }

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(StopCommand))]
    public partial bool IsProgressIndeterminate { get; private set; }

    [ObservableProperty]
    public partial bool IgnoreDependencyFilter { get; set; }

    [ObservableProperty]
    public partial bool InstallDependenciesSeparately { get; set; }

    private DownloadItem? ProductDownload => Product is null ? null : _downloads.GetDownload(Product.ProductId);

    // ── Navigation ───────────────────────────────────────────────

    public async Task LoadAsync(object? parameter)
    {
        AppData.SetQuickLogo(parameter is DownloadItem { LogoUrl: { } logoUrl } ? logoUrl : null);

        var (product, productId, installerType) = parameter switch
        {
            ProductData p => (p, p.ProductId, p.InstallerType),
            DownloadItem { ProductInfo: not null } d => (d.ProductInfo, d.ProductId, d.InstallerType),
            DownloadItem d => ((ProductData?)null, d.ProductId, d.InstallerType),
            string id => ((ProductData?)null, id, InstallerType.Unknown),
            _ => ((ProductData?)null, (string?)null, InstallerType.Unknown),
        };

        if (product is not null)
            ShowProduct(product);
        else if (productId is not null)
            await FetchProductAsync(productId, installerType);
    }

    public void Unload()
    {
        _unloaded = true;
        _pageCts.Cancel();
        // Drop the subscription on the singleton-held item, or it would keep this page alive.
        ActiveDownload = null;
    }

    private async Task FetchProductAsync(string productId, InstallerType installerType)
    {
        IsLoading = true;
        IsOffline = false;
        try
        {
            var product = await _catalog.ProductOrBundleAsync(
                productId,
                installerType,
                _pageCts.Token,
                _locale.Market,
                _locale.Language
            );

            if (_downloads.GetDownload(productId) is { } item)
                item.ProductInfo = product.ProductInfo;

            // The token only guards the network calls, so the page may already be gone.
            if (!_unloaded)
                ShowProduct(product.ProductInfo);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (NetworkErrors.IsNetworkError(ex))
        {
            IsOffline = true;
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync(
                "AppPage_Error_LoadTitle".GetLocalized(),
                "AppPage_Error_LoadMessage".GetLocalizedFormat(ex.Message)
            );
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ShowProduct(ProductData product)
    {
        Product = product;
        AppData.SetValues(
            product.Logo,
            product.Screenshots,
            product.RevisionId,
            product.Version,
            product.Title,
            product.PublisherName,
            product.Description,
            product.Rating,
            product.RatingCount,
            product.Size
        );

        // Show this app's saved choices; off when it has no download, so they never leak between apps.
        var item = _downloads.GetDownload(product.ProductId);
        IgnoreDependencyFilter = item?.IgnoreDependencyFilter ?? false;
        InstallDependenciesSeparately = item?.InstallDependenciesSeparately ?? false;
        _installOptions = new(InstallDependenciesSeparately);

        if (item is not null)
        {
            item.ProductInfo = product;
            if (product.RevisionId is not null)
                _downloads.SetRevision(item, product.RevisionId);
            if (product.InstallerType == InstallerType.Unpackaged)
                _downloads.SetStoreVersion(item, product.Version);
        }

        RefreshActions();

        if (item?.LastInstallError is not null)
            _ = OfferInstallRetryAsync(item);
    }

    // The toggles are the source of truth; mirror each change onto the app's download so a later
    // retry, and the next visit, use it.
    partial void OnIgnoreDependencyFilterChanged(bool value)
    {
        if (ProductDownload is { } item)
            item.IgnoreDependencyFilter = value;
    }

    partial void OnInstallDependenciesSeparatelyChanged(bool value)
    {
        if (ProductDownload is { } item)
            item.InstallDependenciesSeparately = value;
    }

    // ── Install button ───────────────────────────────────────────

    /// <summary>Re-reads what the button should offer: installed, updatable, last attempt failed.</summary>
    private void RefreshActions()
    {
        if (Product is not { } product)
            return;

        var item = _downloads.GetDownload(product.ProductId);
        if (item?.IsActive == true)
        {
            // A job is running (perhaps started before the page was last left): follow it.
            Follow(item);
            return;
        }

        _actionState = new AppActionState(
            LastAttemptFailed: item?.Status is DownloadStatus.Cancelled or DownloadStatus.Failed,
            WasDownloadOnly: item?.WasDownloadOnly == true,
            IsInstalled: IsInstalled(product),
            HasUpdate: HasUpdate(product, item)
        );
        _naturalAction = AppActions.Natural(_actionState);
        ShowActions();
    }

    private void ShowActions()
    {
        PrimaryAction = _chosenAction ?? _naturalAction;
        MenuActions = AppActions.Menu(_naturalAction, _chosenAction, _actionState);
    }

    [RelayCommand]
    private void SelectAction(AppAction action)
    {
        _chosenAction = action == _naturalAction ? null : action;
        ShowActions();
    }

    [RelayCommand]
    private async Task PrimaryActionAsync()
    {
        if (Product is null)
            return;

        // The app may have been installed or removed, or a download finished, while the page was
        // open. If that changed the action, the click only refreshes the button.
        var clicked = PrimaryAction;
        RefreshActions();
        if (PrimaryAction != clicked || IsBusy)
            return;

        if (clicked == AppAction.Open)
        {
            await OpenAppAsync();
            return;
        }

        try
        {
            await StartJobAsync(downloadOnly: clicked == AppAction.Download
                || (clicked == AppAction.Retry && ProductDownload?.WasDownloadOnly == true));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Install button action failed | ProductId={ProductId}", Product.ProductId);
        }
        finally
        {
            _chosenAction = null;
            RefreshActions();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        if (ActiveDownload is { } item)
            _downloads.CancelDownload(item.ProductId);
    }

    private bool CanStop() => ActiveDownload is { Status: not DownloadStatus.Cancelling };

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (Product is not { } product)
            return;

        var title = "AppPage_Error_CheckUpdatesTitle".GetLocalized();
        IsLoading = true;
        try
        {
            var latestVersion = await _versionCheck.GetLatestVersionAsync(
                product.ProductId,
                product.InstallerType,
                _pageCts.Token,
                market: _locale.Market,
                language: _locale.Language
            );

            if (latestVersion is null)
            {
                await _dialogs.ShowMessageAsync(title, "AppPage_Error_VersionCheckMsg".GetLocalized());
                return;
            }

            AppData.Version = latestVersion;
            product.Version = latestVersion;
            if (_downloads.GetDownload(product.ProductId) is { } item)
                _downloads.SetStoreVersion(item, latestVersion);
            RefreshActions();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync(title, "AppPage_Error_UpdateCheckFailed".GetLocalizedFormat(ex.Message));
        }
        finally
        {
            IsLoading = false;
        }
    }

    // ── Jobs ─────────────────────────────────────────────────────

    private async Task StartJobAsync(bool downloadOnly)
    {
        var product = Product!;
        var item = _downloads.AddDownload(product);
        _downloads.SetRevision(item, product.RevisionId);
        item.IsFromUpdateFlow = false; // failures belong to this page, not the Updates banner
        item.WasDownloadOnly = downloadOnly; // so Retry repeats it, even after a restart
        item.IgnoreDependencyFilter = IgnoreDependencyFilter;
        item.InstallDependenciesSeparately = InstallDependenciesSeparately;
        _installOptions = new(InstallDependenciesSeparately);

        // Installing over an installed app (an update) keeps its architecture.
        var installedArchRid = !downloadOnly && product.InstallerType == InstallerType.Packaged
            ? (await _installed.FindAsync(product.PackageFamilyName))?.ArchRid
            : null;

        var request = new PackageJobRequest(
            product.ProductId,
            product.InstallerType,
            _locale.Market,
            _locale.Language,
            DownloadOnly: downloadOnly,
            IgnoreDependencyFilter: IgnoreDependencyFilter,
            Install: _installOptions,
            ArchRid: installedArchRid,
            Title: product.Title,
            PackageFamilyName: product.PackageFamilyName
        );
        var result = await RunJobAsync(item, request, _runner.RunAsync);

        switch (result)
        {
            case { Outcome: PackageJobOutcome.Completed, Stage: PackageJobStage.Download }
                when product.InstallerType == InstallerType.Unpackaged && !downloadOnly:
                await LaunchUnpackagedInstallerAsync(item);
                break;

            case { Unexpected: true }:
                _logger.LogError(
                    result.Error,
                    "Install failed in app page flow | ProductId={ProductId} | IsDownloadOnly={IsDownloadOnly} | InstallerType={InstallerType}",
                    product.ProductId,
                    downloadOnly,
                    product.InstallerType
                );
                break;

            case { Outcome: PackageJobOutcome.Failed, Stage: PackageJobStage.Resolve }:
                var (title, message) = ResolveFailureMessage(result.ResolveFailure);
                await _dialogs.ShowMessageAsync(title, message);
                break;
        }
    }

    /// <summary>
    /// Offers a way out of a failed install (force, deferred, dependencies separately, retry) and
    /// retries from the downloaded files. A retry that fails again comes back here.
    /// </summary>
    private async Task OfferInstallRetryAsync(DownloadItem item)
    {
        if (item.LastInstallError is not { } error || item.ProductId != Product?.ProductId)
            return;

        PackageInstallOptions? retry;
        try
        {
            retry = await _dialogs.AskInstallRetryAsync(error, _installOptions);
        }
        finally
        {
            // Don't ask again for the same failure on the next status change or visit.
            _downloads.SetLastError(item.ProductId, null);
        }

        if (retry is not { } options || _unloaded)
            return;

        _installOptions = options;
        var request = new PackageJobRequest(
            item.ProductId, item.InstallerType, _locale.Market, _locale.Language,
            Install: options, Title: item.Title, PackageFamilyName: item.PackageFamilyName);
        var result = await RunJobAsync(item, request, _runner.InstallDownloadedAsync);

        // The downloaded files are gone: fetch them again.
        if (result.Error is PackageDownloadException { Failure: PackageDownloadFailure.MissingPackage })
            await StartJobAsync(downloadOnly: false);
    }

    /// <summary>Runs a job for the item with a cancellation token the Stop button and Downloads page can reach.</summary>
    private async Task<PackageJobResult> RunJobAsync(
        DownloadItem item,
        PackageJobRequest request,
        Func<PackageJobRequest, IPackageJobReporter, CancellationToken, Task<PackageJobResult>> run
    )
    {
        using var cts = new CancellationTokenSource();
        _downloads.RegisterCancellationToken(item.ProductId, cts);
        Follow(item);
        PackageJobResult result;
        try
        {
            result = await run(request, new DownloadItemJobReporter(_downloads, item, _dispatcher), cts.Token);
        }
        finally
        {
            _downloads.UnregisterCancellationToken(item.ProductId);
        }

        // The job's final status was applied before this continuation (both are queued on the UI
        // thread), which normally ended the follow. It doesn't when the status didn't change, e.g.
        // an item cancelled before it started that was already Cancelled.
        if (ReferenceEquals(ActiveDownload, item))
            OnJobEnded(item);

        return result;
    }

    // ── Progress line ────────────────────────────────────────────

    private void Follow(DownloadItem item)
    {
        // Late continuations can land after the page left; re-subscribing would leak it.
        if (!_unloaded)
            ActiveDownload = item;
    }

    partial void OnActiveDownloadChanged(DownloadItem? oldValue, DownloadItem? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnActiveDownloadPropertyChanged;
        }

        if (newValue is not null)
        {
            newValue.PropertyChanged += OnActiveDownloadPropertyChanged;
            ShowProgress(newValue);
        }
    }

    private void OnActiveDownloadPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not DownloadItem item)
            return;

        _dispatcher.RunOnUIThread(() => OnFollowedItemChanged(item, e.PropertyName));
    }

    private void OnFollowedItemChanged(DownloadItem item, string? propertyName)
    {
        // A queued event from an item this page no longer follows.
        if (!ReferenceEquals(item, ActiveDownload))
            return;

        ShowProgress(item);

        if (propertyName == nameof(DownloadItem.Status)
            && item.Status is DownloadStatus.Completed or DownloadStatus.Cancelled or DownloadStatus.Failed)
        {
            OnJobEnded(item);
        }
    }

    private void OnJobEnded(DownloadItem item)
    {
        ActiveDownload = null;
        _chosenAction = null;
        RefreshActions();

        if (item.Status == DownloadStatus.Failed)
            _ = OfferInstallRetryAsync(item);
    }

    private void ShowProgress(DownloadItem item)
    {
        StatusText = item.StatusText;
        Progress = item.Progress;
        IsProgressIndeterminate = item.Status is DownloadStatus.Pending or DownloadStatus.Cancelling;
        DetailsText = item.Status switch
        {
            DownloadStatus.Installing => $"{(int)Math.Round(item.Progress)}%",
            DownloadStatus.Downloading => item.DisplayDetailsText,
            _ => string.Empty,
        };
    }

    // ── Launching ────────────────────────────────────────────────

    private async Task OpenAppAsync()
    {
        var product = Product!;
        var title = "AppPage_Error_UnableToOpenTitle".GetLocalized();

        if (product.InstallerType != InstallerType.Unpackaged)
        {
            var launch = await PackagedAppDiscovery.TryLaunchDetailedAsync(product.PackageFamilyName);
            if (!launch.Success)
            {
                await _dialogs.ShowMessageAsync(title, launch.FailureReason switch
                {
                    PackagedAppDiscovery.LaunchFailureReason.NotInstalled => "AppPage_Error_NotInstalledPackaged".GetLocalized(),
                    PackagedAppDiscovery.LaunchFailureReason.NoAppEntries => "AppPage_Error_NoAppEntries".GetLocalized(),
                    _ => "AppPage_Error_CantOpen".GetLocalized(),
                });
            }
            return;
        }

        var win32Launch = await Win32AppDiscovery.TryLaunchDetailedAsync(product.Title);
        if (win32Launch.Success)
            return;

        var message = win32Launch.FailureReason switch
        {
            Win32AppDiscovery.LaunchFailureReason.NotFoundInRegistry => "AppPage_Error_NotInstalledWin32".GetLocalized(),
            Win32AppDiscovery.LaunchFailureReason.MissingLaunchTarget => "AppPage_Error_MissingLaunchTarget".GetLocalized(),
            Win32AppDiscovery.LaunchFailureReason.LaunchTargetNotFoundOnDisk => "AppPage_Error_MissingLaunchFile".GetLocalized(),
            _ => "AppPage_Error_CantOpen".GetLocalized(),
        };
        if (!string.IsNullOrWhiteSpace(win32Launch.InstalledVersion))
            message += "AppPage_Error_InstalledVersion".GetLocalizedFormat(win32Launch.InstalledVersion);

        await _dialogs.ShowMessageAsync(title, message);
    }

    private async Task LaunchUnpackagedInstallerAsync(DownloadItem item)
    {
        var installerPath = item.DownloadedFiles.FirstOrDefault(f => f.IsMainPackage)?.Path;
        if (installerPath is null || !File.Exists(installerPath))
        {
            if (await _dialogs.ConfirmAsync(
                    "AppPage_Error_InstallerMissingTitle".GetLocalized(),
                    "AppPage_Error_InstallerMissingMsg".GetLocalized(),
                    "AppPage_Btn_Retry".GetLocalized(),
                    "Common_Cancel".GetLocalized()))
            {
                await StartJobAsync(downloadOnly: false);
            }
            return;
        }

        if (!await _dialogs.ConfirmAsync(
                "AppPage_Manual_Install_Title".GetLocalized(),
                "AppPage_Manual_Install_Msg".GetLocalized(),
                "AppPage_Btn_OpenInstaller".GetLocalized(),
                "Common_Cancel".GetLocalized()))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = installerPath,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(installerPath) ?? Environment.CurrentDirectory,
            });
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync("AppPage_Error_UnableToOpenInstallerTitle".GetLocalized(), ex.Message);
        }
    }

    // ── Installed state ──────────────────────────────────────────

    private static bool IsInstalled(ProductData product) =>
        product.InstallerType == InstallerType.Unpackaged
            ? Win32AppDiscovery.GetInstalledInfo(product.Title).IsInstalled
            : PackagedAppDiscovery.IsInstalled(product.PackageFamilyName);

    /// <summary>The installed version is older than the Store's (the download's, else the page's).</summary>
    private bool HasUpdate(ProductData product, DownloadItem? item)
    {
        var storeVersion = item?.StoreVersion ?? AppData.Version;
        if (string.IsNullOrWhiteSpace(storeVersion)
            || string.Equals(storeVersion, AppInfo.VersionUnavailable, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (product.InstallerType != InstallerType.Unpackaged)
            return VersionComparison.IsStoreNewer(storeVersion, PackagedAppDiscovery.GetInstalledVersion(product.PackageFamilyName));

        var installedVersion = Win32AppDiscovery.GetInstalledInfo(product.Title).InstalledVersion;
        if (string.IsNullOrWhiteSpace(installedVersion))
            return false;

        return System.Version.TryParse(storeVersion, out var store) && System.Version.TryParse(installedVersion, out var installed)
            ? store > installed
            : !string.Equals(storeVersion, installedVersion, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A specific, actionable title and message for why the download URLs couldn't be found.</summary>
    private static (string Title, string Message) ResolveFailureMessage(DownloadUrlFailureReason? reason)
    {
        var (title, message) = reason switch
        {
            DownloadUrlFailureReason.StoreQueryFailed => ("AppPage_Error_StoreQueryFailedTitle", "AppPage_Error_StoreQueryFailedMsg"),
            DownloadUrlFailureReason.OsVersionIncompatible => ("AppPage_Error_OsIncompatibleTitle", "AppPage_Error_OsIncompatibleMsg"),
            DownloadUrlFailureReason.ArchitectureIncompatible => ("AppPage_Error_ArchIncompatibleTitle", "AppPage_Error_ArchIncompatibleMsg"),
            DownloadUrlFailureReason.NoInstallerAvailable => ("AppPage_Error_NoInstallerTitle", "AppPage_Error_NoInstallerMsg"),
            DownloadUrlFailureReason.DownloadInfoUnavailable => ("AppPage_Error_DownloadInfoTitle", "AppPage_Error_DownloadInfoMsg"),
            DownloadUrlFailureReason.UnsupportedInstallerType => ("AppPage_Error_UnsupportedTypeTitle", "AppPage_Error_UnsupportedTypeMsg"),
            _ => ("AppPage_Error_NotSupportedTitle", "AppPage_Error_NotSupportedMsg"),
        };
        return (title.GetLocalized(), message.GetLocalized());
    }
}
