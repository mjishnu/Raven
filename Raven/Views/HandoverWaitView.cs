using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Raven.Contracts.Services;
using Raven.Views.Shared;

namespace Raven.Views;

/// <summary>
/// What the window shows while a headless owner hands over, until the shell replaces it. Built in code,
/// like the code-only <see cref="MainWindow"/>.
/// </summary>
internal static class HandoverWaitView
{
    /// <summary>The view, and the title bar the window should drag by.</summary>
    internal static (UIElement View, UIElement TitleBar) Create(ILocalizer localizer)
    {
        var titleBar = new Microsoft.UI.Xaml.Controls.TitleBar
        {
            Title = localizer.Get("AppDisplayName"),
            IconSource = new ImageIconSource { ImageSource = new BitmapImage(new Uri("ms-appx:///Assets/Raven.ico")) },
        };
        var loading = new LoadingIndicator
        {
            Text = localizer.Get("Handover_Waiting"),
            IsActive = true,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetRow(loading, 1);

        var root = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition { Height = GridLength.Auto },
                new RowDefinition { Height = new GridLength(1, GridUnitType.Star) },
            },
            Children = { titleBar, loading },
        };
        return (root, titleBar);
    }
}
