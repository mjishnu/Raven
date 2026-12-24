using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Raven.Helpers;
using Windows.System;
using Windows.UI.Core;
using StoreImage = StoreListings.Library.Image;

namespace Raven.Views.Shared;

public sealed partial class ScreenshotViewer : UserControl
{
    private int _index;
    public event RoutedEventHandler? Closed;

    public ScreenshotViewer() => InitializeComponent();

    public static readonly DependencyProperty ScreenshotsProperty = DependencyProperty.Register(
        nameof(Screenshots), typeof(List<StoreImage>), typeof(ScreenshotViewer), new PropertyMetadata(null));
    public List<StoreImage> Screenshots
    {
        get => (List<StoreImage>)GetValue(ScreenshotsProperty);
        set => SetValue(ScreenshotsProperty, value);
    }
    public static readonly DependencyProperty InitialIndexProperty = DependencyProperty.Register(
        nameof(InitialIndex), typeof(int), typeof(ScreenshotViewer), new PropertyMetadata(0));
    public int InitialIndex
    {
        get => (int)GetValue(InitialIndexProperty);
        set => SetValue(InitialIndexProperty, value);
    }

    private void Viewer_Loaded(object sender, RoutedEventArgs e)
    {
        _index = Math.Clamp(InitialIndex, 0, Math.Max(0, Screenshots.Count - 1));
        Refresh();
        CloseScreenshotButton.Focus(FocusState.Programmatic);
    }

    private void Viewer_Unloaded(object sender, RoutedEventArgs e) => ScreenshotImage.Source = null;

    private void Refresh()
    {
        if (Screenshots.Count == 0)
            return;
        var screenshot = Screenshots[_index];
        ScreenshotImage.Source = null;
        if (Uri.TryCreate(screenshot.Url, UriKind.Absolute, out var uri))
        {
            int width = (int)Math.Ceiling(1100 * (XamlRoot?.RasterizationScale ?? 1));
            if (screenshot.Width > 0)
                width = Math.Min(width, screenshot.Width);
            ScreenshotImage.Source = new BitmapImage
            {
                DecodePixelType = DecodePixelType.Physical,
                DecodePixelWidth = width,
                UriSource = uri,
            };
        }
        ScreenshotCounter.Text = "AppPage_LightboxCounter_Format".GetLocalizedFormat(_index + 1, Screenshots.Count);
        PreviousScreenshotButton.IsEnabled = _index > 0;
        NextScreenshotButton.IsEnabled = _index + 1 < Screenshots.Count;
    }

    private void Move(int delta)
    {
        if (Screenshots.Count == 0)
            return;
        var focused = FocusManager.GetFocusedElement(XamlRoot) as Control;
        _index = Math.Clamp(_index + delta, 0, Screenshots.Count - 1);
        Refresh();
        // Moving onto a boundary disables the focused arrow; keep focus in the viewer.
        if (focused is { IsEnabled: false })
            CloseScreenshotButton.Focus(FocusState.Programmatic);
    }

    private void Viewer_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Tab)
            return;
        Control[] controls = [CloseScreenshotButton, PreviousScreenshotButton, NextScreenshotButton];
        var available = controls.Where(control => control.IsEnabled).ToArray();
        var focused = FocusManager.GetFocusedElement(XamlRoot);
        int current = Array.FindIndex(available, control => ReferenceEquals(control, focused));
        bool reverse = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        int next = current < 0 ? (reverse ? available.Length - 1 : 0)
            : (current + (reverse ? -1 : 1) + available.Length) % available.Length;
        available[next].Focus(FocusState.Keyboard);
        e.Handled = true;
    }

    private void Backdrop_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, BackdropSurface))
            return;
        e.Handled = true;
        Closed?.Invoke(this, e);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Closed?.Invoke(this, e);
    private void Previous_Click(object sender, RoutedEventArgs e) => Move(-1);
    private void Next_Click(object sender, RoutedEventArgs e) => Move(1);
    private void Close_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        e.Handled = true;
        Closed?.Invoke(this, new RoutedEventArgs());
    }
    private void Previous_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e) { e.Handled = true; Move(-1); }
    private void Next_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e) { e.Handled = true; Move(1); }
}
