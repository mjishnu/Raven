using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Raven.Contracts.Services;
using Raven.Helpers;
using Raven.Services;
using Raven.ViewModels;
using StoreListings.Library;
using Windows.System;

namespace Raven.Views;

public sealed partial class ShellPage : Page
{
    public ShellViewModel ViewModel { get; }

    public ShellPage(
        ShellViewModel viewModel, NavigationService navigation, NavigationViewService navigationView
    )
    {
        ViewModel = viewModel;
        InitializeComponent();

        App.MainWindow.SetTitleBar(AppTitleBar);
        navigation.Initialize(NavigationFrame);
        navigationView.Initialize(NavigationViewControl);
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnPagePointerPressed), true);
        RegisterBackForwardKeyboardAccelerators();

        if (NavigationViewControl.SettingsItem is NavigationViewItem settingsItem)
        {
            settingsItem.PointerEntered += NavItem_PointerEntered;
            settingsItem.PointerExited += NavItem_PointerExited;
        }
    }

    private readonly MouseNavigationDebounce _mouseNavigation = new();

    private void OnPagePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        var properties = point.Properties;
        var result = false;
        // Ignore button chords with the left, right, and middle buttons
        if (
            properties.IsLeftButtonPressed
            || properties.IsRightButtonPressed
            || properties.IsMiddleButtonPressed
        )
            return;

        // If back or forward are pressed (but not both) navigate appropriately
        var backPressed = properties.IsXButton1Pressed;
        var forwardPressed = properties.IsXButton2Pressed;
        if (backPressed ^ forwardPressed)
        {
            // A bounce of the press just handled: swallow it rather than navigate again.
            if (!_mouseNavigation.Accept(point.Timestamp))
            {
                e.Handled = true;
                return;
            }
            if (backPressed)
            {
                result = TryGoBack();
            }
            if (forwardPressed)
            {
                result = TryGoForward();
            }
        }
        e.Handled = result;
    }

    private void RegisterBackForwardKeyboardAccelerators()
    {
        // Page-wide shortcuts: without this, hovering the title bar shows an "Alt+Left" tooltip.
        KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;

        // Back navigation accelerators
        KeyboardAccelerators.Add(
            BuildKeyboardAccelerator(VirtualKey.Left, VirtualKeyModifiers.Menu)
        );
        KeyboardAccelerators.Add(BuildKeyboardAccelerator(VirtualKey.GoBack));

        // Forward navigation accelerators
        KeyboardAccelerators.Add(
            BuildKeyboardAccelerator(VirtualKey.Right, VirtualKeyModifiers.Menu)
        );
        KeyboardAccelerators.Add(BuildKeyboardAccelerator(VirtualKey.GoForward));
    }

    private KeyboardAccelerator BuildKeyboardAccelerator(
        VirtualKey key,
        VirtualKeyModifiers? modifiers = null
    )
    {
        var keyboardAccelerator = new KeyboardAccelerator() { Key = key };

        if (modifiers.HasValue)
        {
            keyboardAccelerator.Modifiers = modifiers.Value;
        }

        keyboardAccelerator.Invoked += OnKeyboardAcceleratorInvoked;

        return keyboardAccelerator;
    }

    private void OnKeyboardAcceleratorInvoked(
        KeyboardAccelerator sender,
        KeyboardAcceleratorInvokedEventArgs args
    )
    {
        var result = false;

        // Check which key was pressed and navigate accordingly
        if (
            sender.Key == VirtualKey.GoBack
            || (sender.Key == VirtualKey.Left && sender.Modifiers == VirtualKeyModifiers.Menu)
        )
        {
            // Back navigation
            result = TryGoBack();
        }
        else if (
            sender.Key == VirtualKey.GoForward
            || (sender.Key == VirtualKey.Right && sender.Modifiers == VirtualKeyModifiers.Menu)
        )
        {
            // Forward navigation
            result = TryGoForward();
        }

        args.Handled = result;
    }

    private bool TryGoBack() => ViewModel.NavigationService.GoBack();
    private bool TryGoForward() => ViewModel.NavigationService.GoForward();

    private void AppTitleBar_PaneToggleRequested(Microsoft.UI.Xaml.Controls.TitleBar sender, object args) =>
        NavigationViewControl.IsPaneOpen = !NavigationViewControl.IsPaneOpen;

    private void AppTitleBar_BackRequested(Microsoft.UI.Xaml.Controls.TitleBar sender, object args) =>
        ViewModel.NavigationService.GoBack();

    private void SearchBox_QuerySubmitted(
        AutoSuggestBox sender,
        AutoSuggestBoxQuerySubmittedEventArgs args
    )
    {
        // Cancel any pending suggestions
        ViewModel.CancelSuggestions();

        // If a suggestion was explicitly chosen:
        if (args.ChosenSuggestion != null)
        {
            if (args.ChosenSuggestion is string suggestionText)
            {
                // Navigate to SearchPage with the string suggestion text.
                ViewModel.NavigationService.NavigateTo(PageKeys.Search, suggestionText);
            }
            else if (args.ChosenSuggestion is Card cardSuggestion)
            {
                _ = ViewModel.OpenProductAsync(cardSuggestion.ProductId, cardSuggestion.InstallerType);
            }
        }
        else if (!string.IsNullOrWhiteSpace(args.QueryText))
        {
            // No suggestion was chosen; use the typed query for searching.
            ViewModel.NavigationService.NavigateTo(PageKeys.Search, args.QueryText);
        }

        // Clear the items and text of the AutoSuggestBox.
        sender.Text = string.Empty;

        // Close the suggestion list.
        sender.IsSuggestionListOpen = false;

        Focus(FocusState.Programmatic);
    }

    private void CtrlF_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        SearchBox.Focus(FocusState.Programmatic);
    }

    private async void SearchBox_TextChanged(
        AutoSuggestBox sender,
        AutoSuggestBoxTextChangedEventArgs args
    )
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
            return;

        await ViewModel.UpdateSuggestionsAsync(sender.Text);
    }

    private SpringVector3NaturalMotionAnimation? _navigationHover;

    private void NavItem_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is NavigationViewItem { Icon: UIElement icon })
            HoverAnimation.ScaleUp(icon, ref _navigationHover, Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(icon).Compositor);
    }

    private void NavItem_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is NavigationViewItem { Icon: UIElement icon })
            HoverAnimation.ScaleDown(icon, ref _navigationHover, Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(icon).Compositor);
    }

}

public partial class SuggestionTemplateSelector : DataTemplateSelector
{
    public DataTemplate? StringTemplate { get; set; }
    public DataTemplate? CardTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container)
    {
        if (item is string)
        {
            return StringTemplate;
        }
        else if (item is Card)
        {
            return CardTemplate;
        }
        return base.SelectTemplateCore(item, container);
    }
}
