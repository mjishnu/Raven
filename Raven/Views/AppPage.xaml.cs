using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Raven.Helpers;
using Raven.ViewModels;

namespace Raven.Views;

public sealed partial class AppPage : Page
{
    private const string ShareGlyph = "\uE72D";
    private const string ShareSuccessGlyph = "\uE73E";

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
        Bindings.StopTracking();
        ScreenshotRepeater.ItemsSource = null;
        IsScreenshotOpen = false;
        ViewModel.Unload();
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ResetShareGlyph();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppViewModel.MenuActions))
            BuildInstallMenu();
    }

    // ── Install button menu ──────────────────────────────────────

    private void BuildInstallMenu()
    {
        InstallButtonFlyout.Items.Clear();
        foreach (var action in ViewModel.MenuActions)
        {
            if (InstallButtonFlyout.Items.Count > 0)
                InstallButtonFlyout.Items.Add(new MenuFlyoutSeparator());

            var item = new MenuFlyoutItem
            {
                Text = ViewModel.GetActionText(action),
                Command = ViewModel.SelectActionCommand,
                CommandParameter = action,
                Name = $"InstallAction{action}",
                Style = (Style)Application.Current.Resources["InstallActionMenuItemStyle"],
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, item.Text);
            InstallButtonFlyout.Items.Add(item);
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
        ViewModel.CopyShareCommand.Execute("StoreLink");
        await ShowCopiedAsync();
    }

    private async void CopyProductIdMenuItem_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.CopyShareCommand.Execute("ProductId");
        await ShowCopiedAsync();
    }

    private async void CopyPackageFamilyNameMenuItem_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.CopyShareCommand.Execute("PackageFamilyName");
        await ShowCopiedAsync();
    }

    private async Task ShowCopiedAsync()
    {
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
        ScreenshotsScrollViewer.ChangeView(Math.Max(0, ScreenshotsScrollViewer.HorizontalOffset - ScreenshotStep), null, null);

    private void RightArrowButton_Click(object sender, RoutedEventArgs e) =>
        ScreenshotsScrollViewer.ChangeView(
            Math.Min(ScreenshotsScrollViewer.ScrollableWidth, ScreenshotsScrollViewer.HorizontalOffset + ScreenshotStep),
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

    public static readonly DependencyProperty IsScreenshotOpenProperty = DependencyProperty.Register(
        nameof(IsScreenshotOpen), typeof(bool), typeof(AppPage), new PropertyMetadata(false));
    public bool IsScreenshotOpen
    {
        get => (bool)GetValue(IsScreenshotOpenProperty);
        set
        {
            AppDetailsScroller.IsEnabled = !value;
            SetValue(IsScreenshotOpenProperty, value);
        }
    }
    public int SelectedScreenshotIndex => _lightboxIndex;

    private double ScreenshotStep
    {
        get
        {
            // Item zero can be recycled after scrolling deep into the strip.
            for (int index = 0; index < ViewModel.AppData.Screenshots.Count; index++)
            {
                if (ScreenshotRepeater.TryGetElement(index) is FrameworkElement { ActualWidth: > 0 } item)
                    return item.ActualWidth + ((ScreenshotRepeater.Layout as StackLayout)?.Spacing ?? 0);
            }
            return 0;
        }
    }

    private void OpenLightbox(int index)
    {
        if (ViewModel.AppData.Screenshots.Count == 0)
            return;
        _lightboxIndex = Math.Clamp(index, 0, ViewModel.AppData.Screenshots.Count - 1);
        IsScreenshotOpen = true;
        Bindings.Update();
    }

    private void ScreenshotViewer_Closed(object sender, RoutedEventArgs e)
    {
        IsScreenshotOpen = false;
        (ScreenshotRepeater.TryGetElement(_lightboxIndex) as Control)?.Focus(FocusState.Programmatic);
    }
}
