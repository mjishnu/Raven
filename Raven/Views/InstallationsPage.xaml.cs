using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Raven.Helpers;
using Raven.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using WinRT.Interop;

namespace Raven.Views;

public sealed partial class InstallationsPage : Page
{
    public InstallationsViewModel ViewModel { get; }

    public InstallationsPage()
    {
        ViewModel = App.GetService<InstallationsViewModel>();
        InitializeComponent();
        SizeChanged += (_, e) => ApplyViewportSize(e.NewSize);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ShowInstalling();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        // The view model is a singleton: detach everything that would keep this page alive.
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        Bindings.StopTracking();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(InstallationsViewModel.IsInstalling):
                ShowInstalling();
                break;
        }
    }

    private static bool IsIdle(InstallResultState value) => value == InstallResultState.None;
    private static bool IsSuccess(InstallResultState value) => value == InstallResultState.Success;
    private static bool IsFailure(InstallResultState value) => value == InstallResultState.Failure;

    private void ShowInstalling()
    {
        if (!ViewModel.IsInstalling)
        {
            return;
        }

        // Focus the page before the inputs are disabled, or WinUI moves focus to the folder box.
        Focus(FocusState.Programmatic);
    }

    private void ApplyViewportSize(Windows.Foundation.Size size)
    {
        // The drop zone takes two thirds of what's left after the title, progress and path rows.
        DropZoneButton.MinHeight = Math.Max(120, (size.Height - 200) * 2.0 / 3.0);

        // Match the original typography to this page's available width, not the shell window.
        (DropZoneIcon.FontSize, DropZoneText.FontSize) = size.Width switch
        {
            < 500 => (28, 16),
            < 900 => (36, 18),
            _ => (44, 20),
        };
    }

    // ── Pickers and drag-and-drop ────────────────────────────────

    private async void DropZoneButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var files = NativeFilePicker.PickPackageFiles(
                WindowNative.GetWindowHandle(App.MainWindow),
                allowMultiple: false,
                "InstallationsPage_FilePicker_Title".GetLocalized()
            );
            if (files.Count > 0)
                ViewModel.SelectPackage(files[0]);
        }
        catch (Exception ex)
        {
            await ViewModel.ShowPickerErrorAsync(ex);
        }
    }

    private void DropZone_DragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "InstallationsPage_DragCaption".GetLocalized();
        e.DragUIOverride.IsCaptionVisible = true;
        e.Handled = true;
    }

    private async void DropZone_Drop(object sender, DragEventArgs e)
    {
        try
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems))
                return;
            var items = await e.DataView.GetStorageItemsAsync();
            if (items.OfType<StorageFile>().FirstOrDefault() is { } file)
                ViewModel.SelectPackage(file.Path);
        }
        catch (Exception ex)
        {
            await ViewModel.ShowPickerErrorAsync(ex);
        }
    }

    private async void BrowseFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = NativeFilePicker.PickFolder(
                WindowNative.GetWindowHandle(App.MainWindow),
                "InstallationsPage_FolderPicker_Title".GetLocalized());
            if (!string.IsNullOrWhiteSpace(folder))
                ViewModel.CustomInstallFolder = folder;
        }
        catch (Exception ex)
        {
            await ViewModel.ShowPickerErrorAsync(ex);
        }
    }

    private async void SelectDependenciesButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ViewModel.AddDependencies(NativeFilePicker.PickPackageFiles(
                WindowNative.GetWindowHandle(App.MainWindow),
                allowMultiple: true,
                "InstallationsPage_DependencyPicker_Title".GetLocalized()
            ));
        }
        catch (Exception ex)
        {
            await ViewModel.ShowPickerErrorAsync(ex);
        }
    }

    private void MoreOptionsFlyout_Opening(object? sender, object e)
    {
        if (MoreOptionsButton.ActualWidth <= 0 || sender is not MenuFlyout flyout)
            return;
        foreach (var item in flyout.Items)
            item.MinWidth = MoreOptionsButton.ActualWidth;
    }
}
