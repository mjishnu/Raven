using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Raven.Helpers;
using Raven.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace Raven.Views;

public sealed partial class AppPage : Page
{
    private const string ShareGlyph = "";
    private const string ShareSuccessGlyph = "";

    private readonly DotsAnimation _loadingDots = new();
    private CancellationTokenSource? _shareIconResetCts;
    private int _lightboxIndex;

    public AppViewModel ViewModel { get; }

    public AppPage()
    {
        ViewModel = App.GetService<AppViewModel>();
        InitializeComponent();
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadAsync(e.Parameter);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.Unload();
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        StopLoadingDots();
        ResetShareGlyph();
        LightboxOverlay.Visibility = Visibility.Collapsed;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppViewModel.MenuActions):
                BuildInstallMenu();
                break;
            case nameof(AppViewModel.IsLoading) when ViewModel.IsLoading:
                StartLoadingDots();
                break;
            case nameof(AppViewModel.IsLoading):
                StopLoadingDots();
                break;
        }
    }

    // ── Install button menu ──────────────────────────────────────

    private void BuildInstallMenu()
    {
        InstallButtonFlyout.Items.Clear();
        foreach (var action in ViewModel.MenuActions)
        {
            if (InstallButtonFlyout.Items.Count > 0)
                InstallButtonFlyout.Items.Add(new MenuFlyoutSeparator());

            InstallButtonFlyout.Items.Add(new MenuFlyoutItem
            {
                Text = action.ToDisplayText(),
                Command = ViewModel.SelectActionCommand,
                CommandParameter = action,
                MinHeight = 44,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(12, 8, 12, 8),
                FontSize = InstallButton.FontSize,
            });
        }
    }

    // Layout has run by the time a flyout opens, so the anchor's ActualWidth is correct.
    private void InstallButtonFlyout_Opening(object? sender, object e) => MatchItemWidths(InstallButtonFlyout, InstallButton);

    private void MoreOptionsFlyout_Opening(object? sender, object e) => MatchItemWidths((MenuFlyout)sender!, MoreOptionsButton);

    private static void MatchItemWidths(MenuFlyout flyout, FrameworkElement anchor)
    {
        if (anchor.ActualWidth <= 0)
            return;
        foreach (var item in flyout.Items.OfType<MenuFlyoutItem>())
            item.MinWidth = anchor.ActualWidth;
    }

    // ── Loading dots ─────────────────────────────────────────────

    private void StartLoadingDots() => _loadingDots.Start(LoadingDotsText);

    private void StopLoadingDots() => _loadingDots.Stop();

    // ── Share ────────────────────────────────────────────────────

    private void ShareMenuFlyout_Opening(object? sender, object e)
    {
        var product = ViewModel.Product;
        CopyStoreLinkMenuItem.IsEnabled = product is not null;
        CopyProductIdMenuItem.IsEnabled = product is not null;
        CopyPackageFamilyNameMenuItem.IsEnabled = !string.IsNullOrWhiteSpace(product?.PackageFamilyName);
    }

    private async void CopyStoreLinkMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Product is { } product)
            await CopyToClipboardAsync($"https://apps.microsoft.com/detail/{product.ProductId}");
    }

    private async void CopyProductIdMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Product is { } product)
            await CopyToClipboardAsync(product.ProductId);
    }

    private async void CopyPackageFamilyNameMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Product?.PackageFamilyName is { Length: > 0 } packageFamilyName)
            await CopyToClipboardAsync(packageFamilyName);
    }

    /// <summary>Copies the text and briefly shows a check mark on the share button.</summary>
    private async Task CopyToClipboardAsync(string value)
    {
        var package = new DataPackage();
        package.SetText(value);
        Clipboard.SetContent(package);
        Clipboard.Flush();

        ResetShareGlyph();
        _shareIconResetCts = new CancellationTokenSource();
        ShareButtonIcon.Glyph = ShareSuccessGlyph;
        try
        {
            await Task.Delay(1800, _shareIconResetCts.Token);
            ShareButtonIcon.Glyph = ShareGlyph;
        }
        catch (OperationCanceledException) { }
    }

    private void ShareButton_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (ShareButtonIcon.Glyph == ShareSuccessGlyph)
            ResetShareGlyph();
    }

    private void ResetShareGlyph()
    {
        _shareIconResetCts?.Cancel();
        _shareIconResetCts?.Dispose();
        _shareIconResetCts = null;
        ShareButtonIcon.Glyph = ShareGlyph;
    }

    // ── Screenshots ──────────────────────────────────────────────

    private void LeftArrowButton_Click(object sender, RoutedEventArgs e) =>
        ScreenshotsScrollViewer.ChangeView(Math.Max(0, ScreenshotsScrollViewer.HorizontalOffset - 654), null, null);

    private void RightArrowButton_Click(object sender, RoutedEventArgs e) =>
        ScreenshotsScrollViewer.ChangeView(
            Math.Min(ScreenshotsScrollViewer.ScrollableWidth, ScreenshotsScrollViewer.HorizontalOffset + 654),
            null,
            null
        );

    private void ScreenshotRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is Button button)
        {
            button.Tag = args.Index;
            button.Click -= ScreenshotButton_Click;
            button.Click += ScreenshotButton_Click;
        }
    }

    private void ScreenshotButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int index })
            OpenLightbox(index);
    }

    private void OpenLightbox(int index)
    {
        if (ViewModel.AppData.Screenshots.Count == 0)
            return;

        _lightboxIndex = Math.Clamp(index, 0, ViewModel.AppData.Screenshots.Count - 1);
        UpdateLightbox();
        LightboxOverlay.Visibility = Visibility.Visible;
    }

    private void UpdateLightbox()
    {
        var screenshots = ViewModel.AppData.Screenshots;
        var screenshot = screenshots[_lightboxIndex];

        if (!string.IsNullOrWhiteSpace(screenshot.Url))
        {
            // Cap the decode at the displayed size (the lightbox Image has MaxWidth=1100):
            // a full-resolution 4K screenshot otherwise decodes ~33 MB per open/next/prev.
            // Physical decode scaled by the rasterization scale keeps high-DPI sharpness,
            // and clamping to the native width guarantees we never upscale the decode.
            double scale = XamlRoot?.RasterizationScale ?? 1.0;
            int decodeWidth = (int)Math.Ceiling(1100 * scale);
            if (screenshot.Width > 0)
                decodeWidth = Math.Min(decodeWidth, screenshot.Width);

            LightboxImage.Source = new BitmapImage
            {
                DecodePixelType = DecodePixelType.Physical,
                DecodePixelWidth = decodeWidth,
                UriSource = new Uri(screenshot.Url),
            };
        }

        LightboxCounter.Text = "AppPage_LightboxCounter_Format".GetLocalizedFormat(_lightboxIndex + 1, screenshots.Count);
        LightboxLeftButton.IsEnabled = _lightboxIndex > 0;
        LightboxRightButton.IsEnabled = _lightboxIndex < screenshots.Count - 1;
    }

    private void LightboxClose_Click(object sender, RoutedEventArgs e) => LightboxOverlay.Visibility = Visibility.Collapsed;

    private void LightboxBackdrop_Tapped(object sender, TappedRoutedEventArgs e) => LightboxOverlay.Visibility = Visibility.Collapsed;

    private void LightboxLeft_Click(object sender, RoutedEventArgs e)
    {
        if (_lightboxIndex > 0)
        {
            _lightboxIndex--;
            UpdateLightbox();
        }
    }

    private void LightboxRight_Click(object sender, RoutedEventArgs e)
    {
        if (_lightboxIndex < ViewModel.AppData.Screenshots.Count - 1)
        {
            _lightboxIndex++;
            UpdateLightbox();
        }
    }

    private void LightboxNavArea_Tapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;
}
