using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Core.Jobs;
using Raven.Core.Packages;
using Raven.Helpers;
using Raven.Models;
using Raven.Services;
using StoreListings.Library;
using Windows.ApplicationModel.DataTransfer;

namespace Raven.ViewModels;

/// <summary>
/// The app page: the product's details and the install button, which runs the fetch → download →
/// install job and shows its progress. The page calls <see cref="LoadAsync"/> and
/// <see cref="Unload"/> when it is navigated to and from.
/// </summary>
public sealed partial class AppViewModel : ObservableObject
{
    private readonly StoreCatalogService _catalog;
    private readonly IInstalledPackages _installed;
    private readonly IPackageRegistrationState _registration;
    private int _actionRefresh;
    private readonly Win32AppDiscovery _win32;
    private readonly PackagedAppLauncher _launcher;
    private readonly ShellLauncher _shell;
    private readonly PackageJobRunner _runner;
    private readonly DownloadManagerService _downloads;
    private readonly ILocaleService _locale;
    private readonly IDialogService _dialogs;
    private readonly ILogger<AppViewModel> _logger;
    private readonly IUiDispatcher _dispatcher;
    private readonly ILocalizer _localizer;
    private readonly IDownloadUrlResolver _resolver;

    // Cancels product loads and update checks when the page goes away.
    private readonly CancellationTokenSource _pageCts = new();
    private bool _unloaded;
    private bool _ownsJob;
    private bool _showingAutoUpdate;
    private bool _isInstalled;
    private string? _installedVersion;
    private string? _installedArchRid;

    private AppActionState _actionState;
    private AppAction _naturalAction;
    private AppAction? _chosenAction;
    private IReadOnlyList<PackageVersionTarget>? _availableVersions;
    private string? _availableVersionsArchRid;

    // Carried from one install retry to the next, so each retry builds on the last choice.
    private PackageInstallOptions _installOptions;

    public AppViewModel(
        StoreCatalogService catalog,
        IInstalledPackages installed,
        IPackageRegistrationState registration,
        Win32AppDiscovery win32,
        PackagedAppLauncher launcher,
        ShellLauncher shell,
        PackageJobRunner runner,
        DownloadManagerService downloads,
        ILocaleService locale,
        IDialogService dialogs,
        ILogger<AppViewModel> logger,
        IUiDispatcher dispatcher, ILocalizer localizer, IDownloadUrlResolver resolver,
        AutoUpdateSettingsViewModel autoUpdate
    )
    {
        _catalog = catalog;
        _installed = installed;
        _registration = registration;
        _win32 = win32;
        _launcher = launcher;
        _shell = shell;
        _runner = runner;
        _downloads = downloads;
        _locale = locale;
        _dialogs = dialogs;
        _logger = logger;
        _dispatcher = dispatcher;
        _localizer = localizer;
        _resolver = resolver;
        AutoUpdate = autoUpdate;
        AutoUpdate.PreferencesChanged += OnAutoUpdatePreferencesChanged;
    }

    public AppInfo AppData { get; } = new();
    public AutoUpdateSettingsViewModel AutoUpdate { get; }

    public bool CanAutoUpdate => !_unloaded && _isInstalled && Product?.InstallerType == InstallerType.Packaged
        && !string.IsNullOrWhiteSpace(Product.PackageFamilyName);

    [ObservableProperty]
    public partial bool IsAutoUpdateEnabled { get; set; }

    partial void OnIsAutoUpdateEnabledChanged(bool value)
    {
        if (_showingAutoUpdate)
            return;
        if (!CanAutoUpdate)
        {
            ShowAutoUpdate();
            return;
        }
        _ = AutoUpdate.SetAppEnabledAsync(Product!.PackageFamilyName!, value);
    }

    private void OnAutoUpdatePreferencesChanged(object? sender, EventArgs e) => ShowAutoUpdate();

    private void ShowAutoUpdate()
    {
        _showingAutoUpdate = true;
        try
        {
            IsAutoUpdateEnabled = CanAutoUpdate && AutoUpdate.IsAppEnabled(Product!.PackageFamilyName!);
        }
        finally
        {
            _showingAutoUpdate = false;
        }
    }

    private void SetInstalled(bool installed)
    {
        if (SetProperty(ref _isInstalled, installed, nameof(CanAutoUpdate)))
        {
            OnPropertyChanged(nameof(CanCheckForUpdates));
            CheckForUpdatesCommand.NotifyCanExecuteChanged();
        }
        ShowAutoUpdate();
    }

    partial void OnProductChanged(ProductData? value) => SetInstalled(false);

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SelectVersionCommand))]
    [NotifyPropertyChangedFor(nameof(CanAutoUpdate))]
    public partial ProductData? Product { get; private set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsContentVisible))]
    [NotifyCanExecuteChangedFor(nameof(SelectVersionCommand))]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsContentVisible))]
    public partial bool IsOffline { get; private set; }

    public bool IsContentVisible => !IsLoading && !IsOffline;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(PrimaryActionText))]
    public partial AppAction PrimaryAction { get; private set; }

    public string PrimaryActionText => GetActionText(PrimaryAction);

    public string GetActionText(AppAction action) => action.ToDisplayText(_localizer);

    /// <summary>The alternatives in the install button's menu.</summary>
    [ObservableProperty]
    public partial List<AppAction> MenuActions { get; private set; } = [];

    /// <summary>The running job's item; while set, the progress line replaces the install button.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsBusy), nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand), nameof(SelectVersionCommand))]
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

    /// <summary>A non-latest page choice; null keeps automatic Latest behavior.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSelectedVersion), nameof(CanCheckForUpdates))]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    public partial PackageVersionTarget? SelectedVersion { get; set; }

    public bool HasSelectedVersion => SelectedVersion is not null;

    private PackageVersionTarget? ActionVersionTarget =>
        PrimaryAction == AppAction.Retry ? ProductDownload?.VersionTarget : SelectedVersion;

    public bool HasVersionTarget => ActionVersionTarget is not null;

    public string VersionTargetText => ActionVersionTarget is { } target
        ? _localizer.Format("AppPage_Version_SummaryFormat", target.Version)
        : string.Empty;

    partial void OnSelectedVersionChanged(PackageVersionTarget? value)
    {
        _chosenAction = null;
        _actionState = _actionState with
        {
            HasSelectedVersion = value is not null,
            SelectedVersionInstalled = IsInstalledBuild(value, _installedVersion, _installedArchRid),
        };
        _naturalAction = AppActions.Natural(_actionState);
        UpdateActionPresentation();
        _ = RefreshActionsAsync().RunAndLog(_logger, "Refresh selected version actions");
    }

    private bool CanSelectVersion() =>
        !_unloaded && Product is not null && !IsBusy && !IsLoading && ProductDownload?.IsActive != true;

    private bool IsDownloadOnlyAction => PrimaryAction == AppAction.Download
        || (PrimaryAction == AppAction.Retry && ProductDownload?.WasDownloadOnly == true);

    private async Task<string?> GetAutomaticArchRidAsync(ProductData product, bool downloadOnly,
        CancellationToken cancellationToken = default) =>
        !downloadOnly && product.InstallerType == InstallerType.Packaged
            ? (await _installed.FindAsync(product.PackageFamilyName, cancellationToken))?.ArchRid
            : null;

    [RelayCommand(CanExecute = nameof(CanSelectVersion))]
    private async Task SelectVersionAsync()
    {
        if (!CanSelectVersion() || Product is not { } product)
            return;

        var downloadOnly = IsDownloadOnlyAction;
        bool IsCurrentChoice() => !_unloaded && ReferenceEquals(Product, product)
            && ProductDownload?.IsActive != true && IsDownloadOnlyAction == downloadOnly;
        try
        {
            // Latest is automatic, so its metadata must use the same architecture as a new job.
            var archRid = await GetAutomaticArchRidAsync(product, downloadOnly, _pageCts.Token);
            if (!IsCurrentChoice())
                return;
            if (_availableVersions is null || !string.Equals(_availableVersionsArchRid, archRid, StringComparison.OrdinalIgnoreCase))
            {
                IsLoading = true;
                var result = await _resolver.GetVersionsAsync(product.ProductId, product.InstallerType,
                    _locale.Market, _locale.Language, archRid, _pageCts.Token);
                if (!IsCurrentChoice())
                    return;
                IsLoading = false;
                if (result.Failure is not null || result.Versions.Count == 0)
                {
                    var (title, message) = ResolveFailureMessage(result.Failure ?? DownloadUrlFailureReason.NoInstallerAvailable);
                    await _dialogs.ShowMessageAsync(title, message);
                    return;
                }
                _availableVersions = result.Versions;
                _availableVersionsArchRid = archRid;
            }

            var choices = VersionChoice.From(_availableVersions, SystemInfo.GetSystemArchRid(), _localizer);
            var selected = await _dialogs.SelectVersionAsync(product.Title, choices, ActionVersionTarget);
            if (IsCurrentChoice() && selected is not null)
            {
                var failedAttempt = _actionState.LastAttemptFailed && !_actionState.IsPendingRestart;
                var action = downloadOnly ? AppAction.Download : AppAction.Install;
                SelectedVersion = selected.Id == choices[0].Target.Id ? null : selected;
                // Keep the install/download mode for a new attempt, including an explicit Latest choice.
                if (failedAttempt || downloadOnly)
                    SetChosenAction(action);
            }
        }
        catch (OperationCanceledException) when (_pageCts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Version lookup failed | ProductId={ProductId}", product.ProductId);
            IsLoading = false;
            if (!_unloaded)
            {
                var (title, message) = ResolveFailureMessage(DownloadUrlFailureReason.StoreQueryFailed);
                await _dialogs.ShowMessageAsync(title, message);
            }
        }
        finally
        {
            IsLoading = false;
        }
    }

    private DownloadItem? ProductDownload => Product is null ? null : _downloads.GetDownload(Product.ProductId);

    // ── Navigation ───────────────────────────────────────────────

    public async Task LoadAsync(object? parameter)
    {
        _availableVersions = null;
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
            await ShowProductAsync(product);
        else if (productId is not null)
            await FetchProductAsync(productId, installerType);
    }

    public void Unload()
    {
        _unloaded = true;
        AutoUpdate.PreferencesChanged -= OnAutoUpdatePreferencesChanged;
        SetInstalled(false);
        _pageCts.Cancel();
        _availableVersions = null;
        SelectedVersion = null;
        SelectVersionCommand.NotifyCanExecuteChanged();
        // Drop the subscription on the singleton-held item, or it would keep this page alive.
        ActiveDownload = null;
    }

    internal async Task FetchProductAsync(string productId, InstallerType installerType,
        Func<CancellationToken, Task<Product>>? fetchProduct = null)
    {
        IsLoading = true;
        IsOffline = false;
        try
        {
            var product = await (fetchProduct?.Invoke(_pageCts.Token) ?? _catalog.ProductOrBundleAsync(
                productId,
                installerType,
                _pageCts.Token,
                _locale.Market,
                _locale.Language
            ));

            if (_downloads.GetDownload(productId) is { } item)
                item.ProductInfo = product.ProductInfo;

            // The token only guards the network calls, so the page may already be gone.
            if (!_unloaded)
                await ShowProductAsync(product.ProductInfo);
        }
        catch (OperationCanceledException) when (_pageCts.IsCancellationRequested) { }
        catch (Exception ex) when (NetworkErrors.IsNetworkError(ex))
        {
            if (!_unloaded)
                IsOffline = true;
        }
        catch (Exception ex)
        {
            if (_unloaded) return;
            await _dialogs.ShowMessageAsync(
                _localizer.Get("AppPage_Error_LoadTitle"),
                _localizer.Format("AppPage_Error_LoadMessage", ex.Message)
            );
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task ShowProductAsync(ProductData product)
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
        }

        await RefreshActionsAsync();

        if (item?.PersistedError?.Stage == PackageJobStage.Install)
            _ = OfferInstallRetryAsync(item).RunAndLog(_logger, "Install retry prompt");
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
    private async Task RefreshActionsAsync()
    {
        if (_unloaded || Product is not { } product)
            return;

        var item = _downloads.GetDownload(product.ProductId);
        if (item?.IsActive == true)
        {
            // Follow running work immediately, then read whether the app is already installed.
            Follow(item);
        }

        int refresh = ++_actionRefresh;
        bool installed;
        string? installedVersion;
        string? installedArchRid = null;
        bool pending = false;
        try
        {
            if (product.InstallerType == InstallerType.Unpackaged)
            {
                var info = await Task.Run(() => _win32.GetInstalledInfo(product.Title), _pageCts.Token);
                installed = info.IsInstalled;
                installedVersion = info.InstalledVersion;
            }
            else
            {
                var package = await _installed.FindAsync(product.PackageFamilyName, _pageCts.Token);
                installed = package is not null;
                installedVersion = package?.Version.ToString();
                installedArchRid = package?.ArchRid;
                pending = installed && await Task.Run(() => _registration.IsRegistrationPending(package!.PackageFamilyName), _pageCts.Token);
            }
        }
        catch (OperationCanceledException) when (_pageCts.IsCancellationRequested)
        {
            return;
        }
        if (_unloaded || refresh != _actionRefresh || !ReferenceEquals(Product, product))
            return;
        SetInstalled(installed);
        _installedVersion = installedVersion;
        _installedArchRid = installedArchRid;
        item = _downloads.GetDownload(product.ProductId);
        if (item?.IsActive == true)
        {
            Follow(item);
            return;
        }
        _actionState = new AppActionState(
            LastAttemptFailed: item?.Status is DownloadStatus.Cancelled or DownloadStatus.Failed,
            WasDownloadOnly: item?.WasDownloadOnly == true,
            IsInstalled: installed,
            HasUpdate: HasUpdate(product, installedVersion),
            IsPendingRestart: pending,
            HasSelectedVersion: HasSelectedVersion,
            SelectedVersionInstalled: IsInstalledBuild(SelectedVersion, installedVersion, installedArchRid)
        );
        _naturalAction = AppActions.Natural(_actionState);
        if (pending && _chosenAction is not (AppAction.Open or AppAction.Download))
            _chosenAction = null;
        UpdateActionPresentation();
    }

    private void UpdateActionPresentation()
    {
        PrimaryAction = _chosenAction ?? _naturalAction;
        MenuActions = AppActions.Menu(_naturalAction, _chosenAction, _actionState);
        var target = ActionVersionTarget;
        AppData.SetVersionDetails(
            target?.Version ?? Product?.Version,
            target is null ? Product?.RevisionId : null,
            target is null ? Product?.Size : null);
        OnPropertyChanged(nameof(HasVersionTarget));
        OnPropertyChanged(nameof(VersionTargetText));
    }

    [RelayCommand]
    private void SelectAction(AppAction action)
    {
        if (PrimaryAction == AppAction.Retry)
            SelectedVersion = ActionVersionTarget;
        SetChosenAction(action);
    }

    private void SetChosenAction(AppAction action)
    {
        _chosenAction = action == _naturalAction ? null : action;
        UpdateActionPresentation();
    }

    [RelayCommand]
    private async Task PrimaryActionAsync()
    {
        if (Product is null)
            return;

        // The app may have been installed or removed, or a download finished, while the page was
        // open. If that changed the action, the click only refreshes the button.
        var clicked = PrimaryAction;
        var target = ActionVersionTarget;
        await RefreshActionsAsync();
        if (_unloaded || PrimaryAction != clicked || IsBusy || clicked == AppAction.PendingRestart)
            return;

        if (clicked == AppAction.Open)
        {
            await OpenAppAsync();
            return;
        }

        try
        {
            await StartJobAsync(downloadOnly: clicked == AppAction.Download
                || (clicked == AppAction.Retry && ProductDownload?.WasDownloadOnly == true), target);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Install button action failed | ProductId={ProductId}", Product.ProductId);
        }
        finally
        {
            _chosenAction = null;
            await RefreshActionsAsync();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        if (ActiveDownload is { } item)
            _downloads.CancelDownload(item.ProductId);
    }

    private bool CanStop() => ActiveDownload is { Status: not DownloadStatus.Cancelling };

    public bool CanCheckForUpdates => !_unloaded && _isInstalled && !HasSelectedVersion;

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private async Task CheckForUpdatesAsync()
    {
        if (!CanCheckForUpdates || Product is not { } product)
            return;

        var title = _localizer.Get("AppPage_Error_CheckUpdatesTitle");
        _availableVersions = null;
        IsLoading = true;
        try
        {
            var refreshed = await _catalog.ProductOrBundleAsync(
                product.ProductId,
                product.InstallerType,
                _pageCts.Token,
                _locale.Market,
                _locale.Language
            );
            if (_unloaded)
                return;
            await ShowProductAsync(refreshed.ProductInfo);
            if (!_unloaded && refreshed.ProductInfo.Version is null)
            {
                await _dialogs.ShowMessageAsync(title, _localizer.Get("AppPage_Error_VersionCheckMsg"));
            }
        }
        catch (OperationCanceledException) when (_pageCts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_unloaded)
                return;
            product.Version = null;
            AppData.Version = null;
            await RefreshActionsAsync();
            if (!_unloaded)
                await _dialogs.ShowMessageAsync(title, _localizer.Format("AppPage_Error_UpdateCheckFailed", ex.Message));
        }
        finally
        {
            IsLoading = false;
        }
    }

    // ── Jobs ─────────────────────────────────────────────────────

    private async Task StartJobAsync(bool downloadOnly, PackageVersionTarget? target)
    {
        var product = Product!;
        _installOptions = new(InstallDependenciesSeparately);

        // Automatic installs keep the installed architecture; a selected build uses its own.
        var archRid = target is not null ? target.ArchRid
            : await GetAutomaticArchRidAsync(product, downloadOnly);
        if (_unloaded)
            return;

        var request = new PackageJobRequest(
            product.ProductId,
            product.InstallerType,
            _locale.Market,
            _locale.Language,
            DownloadOnly: downloadOnly,
            IgnoreDependencyFilter: IgnoreDependencyFilter,
            Install: _installOptions,
            ArchRid: archRid,
            Title: product.Title,
            PackageFamilyName: product.PackageFamilyName,
            VersionTarget: target
        );
        var result = await RunJobAsync(request, _runner.RunAsync);

        switch (result)
        {
            case { Outcome: PackageJobOutcome.Completed, Stage: PackageJobStage.Download }
                when product.InstallerType == InstallerType.Unpackaged && !downloadOnly:
                await LaunchUnpackagedInstallerAsync(_downloads.GetDownload(product.ProductId)!);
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
        if (_unloaded || item.PersistedError?.Stage != PackageJobStage.Install
            || item.LastInstallError is not { } error || item.ProductId != Product?.ProductId)
            return;

        var failure = item.PersistedError;
        var retry = await _dialogs.AskInstallRetryAsync(error, _installOptions);
        // Another page may have started a job while the dialog was open.
        if (!ReferenceEquals(item.PersistedError, failure))
            return;
        // A failed dialog retains the error, so the next visit can offer the retry again.
        _downloads.SetLastError(item.ProductId, null);

        if (retry is not { } options || _unloaded)
            return;

        _installOptions = options;
        var request = new PackageJobRequest(
            item.ProductId, item.InstallerType, _locale.Market, _locale.Language,
            Install: options, Title: item.Title, PackageFamilyName: item.PackageFamilyName);
        var result = await RunJobAsync(request with
        {
            DownloadOnly = item.WasDownloadOnly,
            IgnoreDependencyFilter = item.IgnoreDependencyFilter,
            VersionTarget = item.VersionTarget,
        }, _runner.InstallDownloadedAsync);

        // The downloaded files are gone: fetch them again.
        if (result?.Error is PackageDownloadException { Failure: PackageDownloadFailure.MissingPackage })
            await StartJobAsync(item.WasDownloadOnly, item.VersionTarget);
    }

    private async Task OfferFailureRetryAsync(DownloadItem item)
    {
        if (_unloaded || item.IsFromUpdateFlow || item.ProductId != Product?.ProductId)
            return;
        if (item.PersistedError?.Stage == PackageJobStage.Download && item.LastInstallError is { } error)
        {
            var failure = item.PersistedError;
            var downloadOnly = item.WasDownloadOnly;
            var target = item.VersionTarget;
            if (await _dialogs.AskDownloadRetryAsync(error) && !_unloaded
                && ReferenceEquals(item.PersistedError, failure))
                await StartJobAsync(downloadOnly, target);
        }
        else if (item.PersistedError?.Stage == PackageJobStage.Install)
            await OfferInstallRetryAsync(item);
    }

    /// <summary>Runs a job for the item with a cancellation token the Stop button and Downloads page can reach.</summary>
    private async Task<PackageJobResult?> RunJobAsync(
        PackageJobRequest request,
        Func<PackageJobRequest, IPackageJobReporter, CancellationToken, Task<PackageJobResult>> run
    )
    {
        using var cts = new CancellationTokenSource();
        var item = _downloads.TryBeginJob(request, cts, product: Product);
        if (item is null)
        {
            if (_downloads.GetDownload(request.ProductId) is { } claimed)
                Follow(claimed);
            return null;
        }
        _downloads.SetRevision(item, Product?.RevisionId);
        _ownsJob = true;
        Follow(item);
        PackageJobResult result;
        try
        {
            result = await run(request, new DownloadItemJobReporter(_downloads, item, _dispatcher), cts.Token);
        }
        finally
        {
            _downloads.EndJob(item.ProductId, cts);
            _ownsJob = false;
        }

        // The job's final status was applied before this continuation (both are queued on the UI
        // thread), which normally ended the follow. It doesn't when the status didn't change, e.g.
        // an item cancelled before it started that was already Cancelled.
        if (ReferenceEquals(ActiveDownload, item))
            OnJobEnded(item);
        else if (item.Status == DownloadStatus.Failed)
            await OfferFailureRetryAsync(item);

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
            && item.Status is DownloadStatus.Completed or DownloadStatus.PendingRestart or DownloadStatus.Cancelled or DownloadStatus.Failed)
        {
            OnJobEnded(item);
        }
    }

    private void OnJobEnded(DownloadItem item)
    {
        ActiveDownload = null;
        _chosenAction = null;
        _ = RefreshActionsAsync().RunAndLog(_logger, "Refresh app actions");

        if (item.Status == DownloadStatus.Failed && !_ownsJob && !item.IsFromUpdateFlow)
            _ = OfferFailureRetryAsync(item).RunAndLog(_logger, "Job retry prompt");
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
        var title = _localizer.Get("AppPage_Error_UnableToOpenTitle");

        if (product.InstallerType != InstallerType.Unpackaged)
        {
            var launch = await _launcher.TryLaunchAsync(product.PackageFamilyName);
            if (!launch.Success)
            {
                await _dialogs.ShowMessageAsync(title, launch.FailureReason switch
                {
                    PackagedLaunchFailure.NotInstalled => _localizer.Get("AppPage_Error_NotInstalledPackaged"),
                    PackagedLaunchFailure.NoAppEntries => _localizer.Get("AppPage_Error_NoAppEntries"),
                    _ => _localizer.Get("AppPage_Error_CantOpen"),
                });
            }
            return;
        }

        var win32Launch = _win32.TryLaunch(product.Title);
        if (win32Launch.Success)
            return;

        var message = win32Launch.FailureReason switch
        {
            Win32AppDiscovery.LaunchFailureReason.NotFoundInRegistry => _localizer.Get("AppPage_Error_NotInstalledWin32"),
            Win32AppDiscovery.LaunchFailureReason.MissingLaunchTarget => _localizer.Get("AppPage_Error_MissingLaunchTarget"),
            Win32AppDiscovery.LaunchFailureReason.LaunchTargetNotFoundOnDisk => _localizer.Get("AppPage_Error_MissingLaunchFile"),
            _ => _localizer.Get("AppPage_Error_CantOpen"),
        };
        if (!string.IsNullOrWhiteSpace(win32Launch.InstalledVersion))
            message += _localizer.Format("AppPage_Error_InstalledVersion", win32Launch.InstalledVersion);

        await _dialogs.ShowMessageAsync(title, message);
    }

    private async Task LaunchUnpackagedInstallerAsync(DownloadItem item)
    {
        if (_unloaded)
            return;
        var installer = item.DownloadedFiles.FirstOrDefault(f => f.IsMainPackage);
        var installerPath = installer?.Path;
        if (installerPath is null || !File.Exists(installerPath))
        {
            var target = item.VersionTarget;
            if (await _dialogs.ConfirmAsync(
                    _localizer.Get("AppPage_Error_InstallerMissingTitle"),
                    _localizer.Get("AppPage_Error_InstallerMissingMsg"),
                    _localizer.Get("AppPage_Btn_Retry"),
                    _localizer.Get("Common_Cancel")) && !_unloaded)
            {
                await StartJobAsync(downloadOnly: false, target);
            }
            return;
        }

        FileStream? launchLease = null;
        try
        {
            // Keep the verified bytes unchanged while the user decides whether to run them.
            launchLease = new FileStream(installerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!await FileHash.MatchesAsync(installerPath, installer!.Hash, null, _pageCts.Token))
                throw new PackageDownloadException(PackageDownloadFailure.HashMismatch,
                    _localizer.Get("Download_Status_HashMismatch"));
        }
        catch (OperationCanceledException) when (_pageCts.IsCancellationRequested)
        {
            launchLease?.Dispose();
            return;
        }
        catch (Exception error)
        {
            launchLease?.Dispose();
            if (_unloaded)
                return;
            _logger.LogWarning(error, "The unpackaged installer could not be verified | ProductId={ProductId}", item.ProductId);
            if (error is PackageDownloadException { Failure: PackageDownloadFailure.HashMismatch })
                _downloads.ForgetFile(item.ProductId, installerPath);
            _downloads.SetLastError(item.ProductId, error, PackageJobStage.Download);
            _downloads.SetStatus(item, DownloadStatus.Failed);
            await OfferFailureRetryAsync(item);
            return;
        }

        using (launchLease)
        {
            if (_unloaded || !await _dialogs.ConfirmAsync(
                    _localizer.Get("AppPage_Manual_Install_Title"),
                    _localizer.Get("AppPage_Manual_Install_Msg"),
                    _localizer.Get("AppPage_Btn_OpenInstaller"),
                    _localizer.Get("Common_Cancel")) || _unloaded)
                return;

            try
            {
                _shell.Open(installerPath);
            }
            catch (Exception ex)
            {
                await _dialogs.ShowMessageAsync(_localizer.Get("AppPage_Error_UnableToOpenInstallerTitle"), ex.Message);
            }
        }
    }

    // ── Installed state ──────────────────────────────────────────

    /// <summary>The picked build is the installed one: same version, and a neutral bundle or the same architecture.</summary>
    private static bool IsInstalledBuild(PackageVersionTarget? target, string? installedVersion, string? installedArchRid) =>
        target is not null
        && System.Version.TryParse(target.Version, out var picked)
        && System.Version.TryParse(installedVersion, out var installed)
        && picked == installed
        && (target.ArchRid is null || installedArchRid is null
            || string.Equals(target.ArchRid, installedArchRid, StringComparison.OrdinalIgnoreCase));

    /// <summary>Compares the verified Store version against one installed-state snapshot.</summary>
    private static bool HasUpdate(ProductData product, string? installedVersion)
    {
        var storeVersion = product.Version;
        if (string.IsNullOrWhiteSpace(storeVersion) || string.IsNullOrWhiteSpace(installedVersion)
            || string.Equals(storeVersion, AppInfo.VersionUnavailable, StringComparison.OrdinalIgnoreCase))
            return false;
        if (product.InstallerType != InstallerType.Unpackaged)
            return VersionComparison.IsStoreNewer(storeVersion, installedVersion);
        return System.Version.TryParse(storeVersion, out var store) && System.Version.TryParse(installedVersion, out var installed)
            ? store > installed
            : !string.Equals(storeVersion, installedVersion, StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand]
    private void CopyShare(string kind)
    {
        if (Product is not { } product)
            return;
        var value = kind switch
        {
            "StoreLink" => $"https://apps.microsoft.com/detail/{product.ProductId}",
            "ProductId" => product.ProductId,
            "PackageFamilyName" => product.PackageFamilyName,
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(value))
            return;
        var package = new DataPackage();
        package.SetText(value);
        Clipboard.SetContent(package);
        Clipboard.Flush();
    }

    /// <summary>A specific, actionable title and message for why the download URLs couldn't be found.</summary>
    private (string Title, string Message) ResolveFailureMessage(DownloadUrlFailureReason? reason)
    {
        var (title, message) = reason switch
        {
            DownloadUrlFailureReason.StoreQueryFailed => ("AppPage_Error_StoreQueryFailedTitle", "AppPage_Error_StoreQueryFailedMsg"),
            DownloadUrlFailureReason.OsVersionIncompatible => ("AppPage_Error_OsIncompatibleTitle", "AppPage_Error_OsIncompatibleMsg"),
            DownloadUrlFailureReason.ArchitectureIncompatible => ("AppPage_Error_ArchIncompatibleTitle", "AppPage_Error_ArchIncompatibleMsg"),
            DownloadUrlFailureReason.NoInstallerAvailable => ("AppPage_Error_NoInstallerTitle", "AppPage_Error_NoInstallerMsg"),
            DownloadUrlFailureReason.DownloadInfoUnavailable => ("AppPage_Error_DownloadInfoTitle", "AppPage_Error_DownloadInfoMsg"),
            DownloadUrlFailureReason.SelectedVersionUnavailable => ("AppPage_Error_DownloadInfoTitle", "AppPage_Version_Unavailable"),
            DownloadUrlFailureReason.UnsupportedInstallerType => ("AppPage_Error_UnsupportedTypeTitle", "AppPage_Error_UnsupportedTypeMsg"),
            _ => ("AppPage_Error_NotSupportedTitle", "AppPage_Error_NotSupportedMsg"),
        };
        return (_localizer.Get(title), _localizer.Get(message));
    }
}
