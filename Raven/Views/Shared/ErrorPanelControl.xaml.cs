using System.Windows.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Raven.Models;

namespace Raven.Views.Shared;

/// <summary>Shows a <see cref="LoadError"/> with Retry; hidden while there is none.</summary>
public sealed partial class ErrorPanelControl : UserControl
{
    public static readonly DependencyProperty ErrorProperty = DependencyProperty.Register(
        nameof(Error), typeof(LoadError), typeof(ErrorPanelControl), new PropertyMetadata(null, OnErrorChanged));
    public LoadError? Error
    {
        get => (LoadError?)GetValue(ErrorProperty);
        set => SetValue(ErrorProperty, value);
    }

    public static readonly DependencyProperty RetryCommandProperty = DependencyProperty.Register(
        nameof(RetryCommand), typeof(ICommand), typeof(ErrorPanelControl), new PropertyMetadata(null));
    public ICommand? RetryCommand
    {
        get => (ICommand?)GetValue(RetryCommandProperty);
        set => SetValue(RetryCommandProperty, value);
    }

    public ErrorPanelControl() => InitializeComponent();

    // Not an x:Bind: a function binding is skipped when its argument becomes null, so the panel would never hide.
    private static void OnErrorChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((ErrorPanelControl)sender).Visibility = args.NewValue is null ? Visibility.Collapsed : Visibility.Visible;
}
