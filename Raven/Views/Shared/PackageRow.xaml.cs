using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Raven.Models;

namespace Raven.Views.Shared;

public sealed partial class PackageRow : UserControl
{
    public PackageRow() => InitializeComponent();

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(PackageRow), new PropertyMetadata(string.Empty));
    public string Title
    {
        get => (string?)GetValue(TitleProperty) ?? string.Empty;
        set => SetValue(TitleProperty, value);
    }

    public static readonly DependencyProperty LogoUrlProperty = DependencyProperty.Register(
        nameof(LogoUrl), typeof(string), typeof(PackageRow), new PropertyMetadata(string.Empty));
    public string LogoUrl
    {
        get => (string?)GetValue(LogoUrlProperty) ?? string.Empty;
        set => SetValue(LogoUrlProperty, value);
    }

    public static readonly DependencyProperty SecondaryTextProperty = DependencyProperty.Register(
        nameof(SecondaryText), typeof(string), typeof(PackageRow), new PropertyMetadata(string.Empty));
    public string SecondaryText
    {
        get => (string?)GetValue(SecondaryTextProperty) ?? string.Empty;
        set => SetValue(SecondaryTextProperty, value);
    }

    public static readonly DependencyProperty StatusTextProperty = DependencyProperty.Register(
        nameof(StatusText), typeof(string), typeof(PackageRow), new PropertyMetadata(string.Empty));
    public string StatusText
    {
        get => (string?)GetValue(StatusTextProperty) ?? string.Empty;
        set => SetValue(StatusTextProperty, value);
    }

    public static readonly DependencyProperty DetailsTextProperty = DependencyProperty.Register(
        nameof(DetailsText), typeof(string), typeof(PackageRow), new PropertyMetadata(string.Empty));
    public string DetailsText
    {
        get => (string?)GetValue(DetailsTextProperty) ?? string.Empty;
        set => SetValue(DetailsTextProperty, value);
    }

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(PackageRow), new PropertyMetadata(false));
    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public static readonly DependencyProperty IsProgressVisibleProperty = DependencyProperty.Register(
        nameof(IsProgressVisible), typeof(bool), typeof(PackageRow), new PropertyMetadata(false));
    public bool IsProgressVisible
    {
        get => (bool)GetValue(IsProgressVisibleProperty);
        set => SetValue(IsProgressVisibleProperty, value);
    }

    public static readonly DependencyProperty IsProgressIndeterminateProperty = DependencyProperty.Register(
        nameof(IsProgressIndeterminate), typeof(bool), typeof(PackageRow), new PropertyMetadata(false));
    public bool IsProgressIndeterminate
    {
        get => (bool)GetValue(IsProgressIndeterminateProperty);
        set => SetValue(IsProgressIndeterminateProperty, value);
    }

    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(PackageRow), new PropertyMetadata(0d));
    public double Progress
    {
        get => (double)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    public static readonly DependencyProperty LeadingContentProperty = DependencyProperty.Register(
        nameof(LeadingContent), typeof(object), typeof(PackageRow), new PropertyMetadata(null));
    public object? LeadingContent
    {
        get => (object?)GetValue(LeadingContentProperty);
        set => SetValue(LeadingContentProperty, value);
    }

    public static readonly DependencyProperty TrailingContentProperty = DependencyProperty.Register(
        nameof(TrailingContent), typeof(object), typeof(PackageRow), new PropertyMetadata(null));
    public object? TrailingContent
    {
        get => (object?)GetValue(TrailingContentProperty);
        set => SetValue(TrailingContentProperty, value);
    }

    public static string FormatDetails(DownloadStatus status, string? details, double progress) => status switch
    {
        DownloadStatus.Downloading => details ?? string.Empty,
        DownloadStatus.Installing => $"{progress:0}%",
        _ => string.Empty,
    };
}
