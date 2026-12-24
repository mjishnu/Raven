using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Raven.Contracts.Services;
using Raven.Helpers;
using Raven.Models;

namespace Raven.Views.Dialogs;

public sealed partial class VersionSelectionContent : UserControl
{
    public string Subtitle { get; }
    public string Footnote { get; }
    public static string LatestText => "AppPage_Version_Latest".GetLocalized();
    public PackageVersionTarget? SelectedVersion => (VersionsList.SelectedItem as VersionChoice)?.Target;

    public VersionSelectionContent(
        IReadOnlyList<VersionChoice> choices,
        PackageVersionTarget? selected,
        ILocalizer localizer)
    {
        Subtitle = localizer.Get("AppPage_Version_Subtitle");
        Footnote = localizer.Get("AppPage_Version_Footnote");
        InitializeComponent();
        AutomationProperties.SetName(VersionsList, localizer.Get("AppPage_Version_ListName"));
        VersionsList.ContainerContentChanging += VersionsList_ContainerContentChanging;
        VersionsList.ItemsSource = choices.ToList();
        VersionsList.SelectedItem = choices.FirstOrDefault(choice => choice.Target.Id == selected?.Id)
            ?? (choices.Count > 0 ? choices[0] : null);
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (VersionsList.SelectedItem is { } selected)
            VersionsList.ScrollIntoView(selected);
    }

    private static void VersionsList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && args.Item is VersionChoice choice)
        {
            var name = $"{choice.Target.Version} · {choice.ArchText}";
            if (choice.IsLatest)
                name += $" · {LatestText}";
            AutomationProperties.SetName(args.ItemContainer, name);
        }
    }

    public static string KindGlyph(VersionKind kind) => kind switch
    {
        VersionKind.Native => "\uE770", // System
        VersionKind.Compatible => "\uE950", // Component
        _ => "\uE774", // Globe
    };

    public static Visibility NativeVisibility(VersionKind kind) =>
        kind == VersionKind.Native ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility FallbackVisibility(VersionKind kind) =>
        kind == VersionKind.Native ? Visibility.Collapsed : Visibility.Visible;
}
