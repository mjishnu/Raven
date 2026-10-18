using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Raven.Contracts.Services;
using Raven.Models;
using Raven.Services;

namespace Raven.ViewModels;

public partial class DownloadsViewModel : ObservableObject
{
    private readonly INavigationService _navigationService;
    private readonly DownloadManagerService _downloads;
    private readonly ShellLauncher _shell;

    public DownloadsViewModel(INavigationService navigationService, DownloadManagerService downloads, ShellLauncher shell)
    {
        _shell = shell;
        _navigationService = navigationService;
        _downloads = downloads;
    }

    public ObservableCollection<DownloadItem> Downloads => _downloads.Downloads;

    // AppPage fetches the product itself when the item has no product info.
    [RelayCommand]
    private void OpenApp(DownloadItem item) => _navigationService.NavigateTo(typeof(AppViewModel).FullName!, item);

    [RelayCommand]
    private void Cancel(string productId) => _downloads.CancelDownload(productId);

    [RelayCommand]
    private void Remove(string productId) => _downloads.RemoveDownload(productId);

    [RelayCommand]
    private void OpenDownloadsFolder()
    {
        var folder = _downloads.DownloadsRootFolder;
        Directory.CreateDirectory(folder);
        _shell.Open(folder);
    }
}
