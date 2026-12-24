using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Raven.Contracts.Services;
using Raven.Helpers;
using Raven.Services;

namespace Raven.ViewModels;

public enum InstallResultState
{
    None,
    Success,
    Failure,
}

/// <summary>
/// The Install page: installs a local package normally, or (advanced mode) as a loose package in a
/// chosen folder. A singleton, so the inputs and a running install survive navigating away; nothing
/// is saved to disk.
/// </summary>
public sealed partial class InstallationsViewModel : ObservableObject
{
    private static readonly string[] PackageExtensions = [".appx", ".msix", ".appxbundle", ".msixbundle"];

    private readonly DownloadManagerService _downloads;
    private readonly IPackageInstaller _installer;
    private readonly CustomAppPackageInstaller _customInstaller;
    private readonly IArchitectureSelectorService _architecture;
    private readonly SideloadingCheckService _sideloading;
    private readonly ShellLauncher _shell;
    private readonly IDialogService _dialogs;
    private readonly ILogger<InstallationsViewModel> _logger;
    private readonly List<string> _dependencyPaths = [];

    public InstallationsViewModel(
        DownloadManagerService downloads,
        IPackageInstaller installer,
        CustomAppPackageInstaller customInstaller,
        IArchitectureSelectorService architecture,
        SideloadingCheckService sideloading,
        ShellLauncher shell,
        IDialogService dialogs,
        ILogger<InstallationsViewModel> logger
    )
    {
        _downloads = downloads;
        _installer = installer;
        _customInstaller = customInstaller;
        _architecture = architecture;
        _sideloading = sideloading;
        _shell = shell;
        _dialogs = dialogs;
        _logger = logger;
    }

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(InstallCommand))]
    public partial string? SelectedPackagePath { get; private set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanChooseDependencyMode))]
    public partial bool AdvancedInstallEnabled { get; set; }

    [ObservableProperty]
    public partial string? CustomInstallFolder { get; set; }

    [ObservableProperty]
    public partial bool RemoveSignature { get; set; }

    [ObservableProperty]
    public partial bool SkipRegistration { get; set; }

    [ObservableProperty]
    public partial bool CreateStartMenuShortcut { get; set; } = true;

    [ObservableProperty]
    public partial bool CreateDesktopShortcut { get; set; } = true;

    [ObservableProperty]
    public partial bool InstallDependenciesSeparately { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(DependenciesText), nameof(HasDependencies))]
    public partial int DependencyCount { get; private set; }

    public bool HasDependencies => DependencyCount > 0;

    public string DependenciesText =>
        DependencyCount == 0 ? string.Empty : "InstallationsPage_Dependencies_Count".GetLocalizedFormat(DependencyCount);

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanEdit), nameof(CanChooseDependencyMode))]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand))]
    public partial bool IsInstalling { get; private set; }

    /// <summary>The inputs are editable (no install running).</summary>
    public bool CanEdit => !IsInstalling;

    /// <summary>Loose installs always install dependencies separately, so the choice is locked there.</summary>
    public bool CanChooseDependencyMode => CanEdit && !AdvancedInstallEnabled;

    [ObservableProperty]
    public partial double ProgressPercent { get; private set; }

    /// <summary>How the last install ended, shown on the Install button until a new package is picked.</summary>
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(InstallCommand))]
    public partial InstallResultState InstallResult { get; private set; }

    partial void OnAdvancedInstallEnabledChanged(bool value)
    {
        if (!value)
        {
            RemoveSignature = false;
            SkipRegistration = false;
            CreateStartMenuShortcut = true;
            CreateDesktopShortcut = true;
        }

        // Loose installs always register dependencies on their own.
        InstallDependenciesSeparately = value;
    }

    /// <summary>Picks the package to install; anything that isn't an app package is ignored.</summary>
    public void SelectPackage(string? path)
    {
        if (path is not null && !PackageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            return;

        SelectedPackagePath = path;
        InstallResult = InstallResultState.None;
    }

    [RelayCommand]
    private void ClearPackage() => SelectPackage(null);

    [RelayCommand]
    private void ClearFolder() => CustomInstallFolder = null;

    /// <summary>Adds to the selected dependencies, skipping ones already selected.</summary>
    public void AddDependencies(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            if (!_dependencyPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
                _dependencyPaths.Add(path);
        }
        OnDependenciesChanged();
    }

    [RelayCommand]
    private void ClearDependencies()
    {
        _dependencyPaths.Clear();
        OnDependenciesChanged();
    }

    private void OnDependenciesChanged()
    {
        DependencyCount = _dependencyPaths.Count;
        InstallDependenciesSeparately = AdvancedInstallEnabled;
    }

    public Task ShowPickerErrorAsync(Exception error) =>
        _dialogs.ShowMessageAsync("InstallationsPage_FilePicker_Error".GetLocalized(), error.Message);

    private bool CanInstall() => !IsInstalling && SelectedPackagePath is not null && InstallResult == InstallResultState.None;

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallAsync()
    {
        using var claim = _downloads.TryBeginLocalInstall();
        if (claim is null)
            return;
        if (AdvancedInstallEnabled)
            await InstallLooseAsync(SelectedPackagePath!);
        else
            await InstallPackageAsync(SelectedPackagePath!);
    }

    private async Task InstallPackageAsync(string path)
    {
        var dependencies = _dependencyPaths.ToList();
        var options = new PackageInstallOptions(InstallDependenciesSeparately);

        while (true)
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Install start | Path={Path} | Options={Options}", path, options);
            }
            var error = await RunInstallAsync(() =>
                _installer.InstallAsync(path, dependencies, new Progress<int>(ShowProgress), options, CancellationToken.None));

            if (error is null)
                return;

            _logger.LogError(error, "Install failed | Path={Path} | Options={Options}", path, options);
            if (await _dialogs.AskInstallRetryAsync(error, options) is not { } retry)
                return;
            options = retry;
        }
    }

    private async Task InstallLooseAsync(string path)
    {
        var title = "Install_Dialog_Title".GetLocalized();

        if (!SkipRegistration && !_sideloading.IsDeveloperModeEnabled())
        {
            if (await _dialogs.ConfirmAsync(
                    "DeveloperMode_DisabledTitle".GetLocalized(),
                    "DeveloperMode_DisabledMessage".GetLocalized(),
                    "DeveloperMode_EnableButton".GetLocalized(),
                    "DeveloperMode_CancelButton".GetLocalized()))
            {
                await _shell.OpenDeveloperSettingsAsync();
            }
            return;
        }

        var folder = CustomInstallFolder;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            await _dialogs.ShowMessageAsync(title, "Install_Error_NoFolderSelected".GetLocalized());
            return;
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Custom install start | Path={Path} | Folder={Folder} | RemoveSig={RemoveSig} | Deps={Deps}",
                path, folder, RemoveSignature, _dependencyPaths.Count);
        }

        // Read the inputs here, on the UI thread; the install itself runs on a background thread.
        var (removeSignature, skipRegistration, startMenuShortcut, desktopShortcut) =
            (RemoveSignature, SkipRegistration, CreateStartMenuShortcut, CreateDesktopShortcut);
        var request = new LooseInstallRequest(
            path, folder, _architecture.SelectedArchRid, removeSignature, skipRegistration,
            startMenuShortcut, desktopShortcut, _dependencyPaths.ToList());

        // Created here, on the UI thread, so progress reports come back to it.
        var progress = new Progress<int>(ShowProgress);

        var error = await RunInstallAsync(() => Task.Run(() =>
            _customInstaller.InstallAsync(request, progress, CancellationToken.None)));

        if (error is CustomInstallException custom)
            await _dialogs.ShowMessageAsync(title, CustomInstallErrorMessage(custom));
        else if (error is not null)
            await _dialogs.ShowInstallErrorAsync(error);
    }

    /// <summary>Runs one install with the progress UI, then resets the inputs. Returns the failure, if any.</summary>
    private async Task<Exception?> RunInstallAsync(Func<Task> install)
    {
        ProgressPercent = 0;
        InstallResult = InstallResultState.None;
        IsInstalling = true;

        Exception? error = null;
        try
        {
            await install();
        }
        catch (Exception ex)
        {
            error = ex;
        }

        InstallResult = error is null ? InstallResultState.Success : InstallResultState.Failure;
        SelectedPackagePath = null;
        CustomInstallFolder = null;
        RemoveSignature = false;
        SkipRegistration = false;
        CreateStartMenuShortcut = true;
        CreateDesktopShortcut = true;
        ClearDependencies();
        IsInstalling = false;
        return error;
    }

    private void ShowProgress(int percent) => ProgressPercent = Math.Clamp(percent, 0, 100);

    private static string CustomInstallErrorMessage(CustomInstallException error) =>
        error.Reason switch
        {
            CustomInstallError.FolderExists => "Install_Error_FolderExists".GetLocalizedFormat(error.FolderName ?? string.Empty),
            CustomInstallError.NoCompatibleArch => "Install_Error_NoInstallableArch".GetLocalized(),
            CustomInstallError.ManifestMissing => "Install_Error_ManifestMissing".GetLocalized(),
            CustomInstallError.ExecutableNotFound => "Install_Error_ExecutableNotFound".GetLocalized(),
            _ => "Install_Error_Generic".GetLocalizedFormat(error.Message),
        };
}
