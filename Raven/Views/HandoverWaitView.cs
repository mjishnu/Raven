using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Raven.Contracts.Services;

namespace Raven.Views;

/// <summary>
/// What the window shows while a headless owner hands over, until the shell replaces it. Built in code,
/// like the code-only <see cref="MainWindow"/>.
/// </summary>
internal static class HandoverWaitView
{
    internal static UIElement Create(ILocalizer localizer)
    {
        var panel = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 16,
        };
        panel.Children.Add(new ProgressRing { IsActive = true });
        panel.Children.Add(new TextBlock
        {
            Text = localizer.Get("Handover_Waiting"),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        });
        return panel;
    }
}
