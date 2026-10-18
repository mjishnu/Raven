using System.ComponentModel;
using System.Collections;
using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using StoreListings.Library;
using Raven.Helpers;
using Raven.layouts;
using Raven.ViewModels;
using Windows.Foundation;

namespace Raven.Views.Shared;

public sealed partial class CardViewControl : UserControl
{
    #region Fields
    private Compositor? _compositor;
    private SpringVector3NaturalMotionAnimation? _springAnimation;
    private bool filterBtnActive = false;
    private readonly DotsAnimation _loadingDots = new();
    private bool _showingLoading;

    // True while the list is scrolled to the bottom; lets a resize keep the end pinned.
    private bool _atEnd;

    // Suppresses scroll-position saves while we programmatically restore/anchor the view.
    private bool _restorePending;
    private bool _cleaned;

    private const double EndThreshold = 4.0;
    private const double LoadMoreThreshold = 200.0;
    #endregion

    #region Constructor
    public CardViewControl()
    {
        InitializeComponent();
        // Classic ScrollViewer is available immediately after InitializeComponent (no deferred
        // template hookup like ItemsView.ScrollView), so subscribe directly.
        Scroller.ViewChanged += Scroller_ViewChanged;
        Scroller.SizeChanged += Scroller_SizeChanged;
        Loaded += CardViewControl_Loaded;
        Unloaded += CardViewControl_Unloaded;
    }
    #endregion

    #region Dependency Properties

    public static readonly DependencyProperty ViewModelProperty = DependencyProperty.Register(
        nameof(ViewModel),
        typeof(CardListViewModel),
        typeof(CardViewControl),
        new PropertyMetadata(null, (owner, args) =>
            ((CardViewControl)owner).OnViewModelChanged(args.OldValue as CardListViewModel, args.NewValue as CardListViewModel))
    );

    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource),
        typeof(IEnumerable),
        typeof(CardViewControl),
        new PropertyMetadata(null)
    );

    public static readonly DependencyProperty ItemSourceFilter1Property =
        DependencyProperty.Register(
            nameof(ItemSourceFilter1),
            typeof(List<string>),
            typeof(CardViewControl),
            new PropertyMetadata(null)
        );

    public static readonly DependencyProperty ItemSourceFilter2Property =
        DependencyProperty.Register(
            nameof(ItemSourceFilter2),
            typeof(List<string>),
            typeof(CardViewControl),
            new PropertyMetadata(null)
        );

    public static readonly DependencyProperty SelectedFilter1Property = DependencyProperty.Register(
        nameof(SelectedFilterIndex1),
        typeof(int),
        typeof(CardViewControl),
        new PropertyMetadata(0)
    );

    public static readonly DependencyProperty SelectedFilter2Property = DependencyProperty.Register(
        nameof(SelectedFilterIndex2),
        typeof(int),
        typeof(CardViewControl),
        new PropertyMetadata(0)
    );

    public static readonly DependencyProperty HeaderTextProperty = DependencyProperty.Register(
        nameof(HeaderText),
        typeof(string),
        typeof(CardViewControl),
        new PropertyMetadata(null)
    );
    #endregion

    #region Properties
    public CardListViewModel ViewModel
    {
        get => (CardListViewModel)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public IEnumerable ItemsSource
    {
        get => (IEnumerable)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public List<string> ItemSourceFilter1
    {
        get => (List<string>)GetValue(ItemSourceFilter1Property);
        set => SetValue(ItemSourceFilter1Property, value);
    }

    public List<string> ItemSourceFilter2
    {
        get => (List<string>)GetValue(ItemSourceFilter2Property);
        set => SetValue(ItemSourceFilter2Property, value);
    }

    public int SelectedFilterIndex1
    {
        get => (int)GetValue(SelectedFilter1Property);
        set => SetValue(SelectedFilter1Property, value);
    }

    public int SelectedFilterIndex2
    {
        get => (int)GetValue(SelectedFilter2Property);
        set => SetValue(SelectedFilter2Property, value);
    }

    public string HeaderText
    {
        get => (string)GetValue(HeaderTextProperty);
        set => SetValue(HeaderTextProperty, value);
    }
    #endregion

    #region Event Handlers
    private void Element_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        // Ensure compositor is initialized
        if (_compositor == null)
        {
            _compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        }

        HoverAnimation.ScaleUp(sender, ref _springAnimation, _compositor);
    }

    private void Element_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        // Ensure compositor is initialized
        if (_compositor == null)
        {
            _compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        }

        HoverAnimation.ScaleDown(sender, ref _springAnimation, _compositor);
    }

    private void Card_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.Tag is Card card)
        {
            _ = ViewModel.OpenProductAsync(card.ProductId, card.InstallerType);
        }
        else
        {
            Debug.WriteLine("Failed to get card for navigation");
        }
    }

    private void FilterButton_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button button && filterBtnActive == false)
        {
            // Apply border without animation
            button.BorderThickness = new Thickness(1);
        }
    }

    private void FilterButton_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button button && filterBtnActive == false)
        {
            // Remove border without animation
            button.BorderThickness = new Thickness(0);
        }
    }

    #endregion


    private void OnViewModelChanged(CardListViewModel? oldValue, CardListViewModel? newValue)
    {
        if (oldValue is not null)
            oldValue.PropertyChanged -= OnViewModelPropertyChanged;
        if (newValue is not null)
            newValue.PropertyChanged += OnViewModelPropertyChanged;
        RenderState();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args) => RenderState();

    private void RenderState()
    {
        if (ViewModel is not { } model)
            return;
        if (model.IsLoading != _showingLoading)
        {
            _showingLoading = model.IsLoading;
            if (_showingLoading)
                _loadingDots.Start(LoadingDotsText);
            else
                _loadingDots.Stop();
        }
        LoadingOverlay.Visibility = model.IsLoading ? Visibility.Visible : Visibility.Collapsed;
        Scroller.Visibility = !model.IsLoading && !model.HasError ? Visibility.Visible : Visibility.Collapsed;
        NoResultsPanel.Visibility = !model.IsBusy && !model.HasError && model.Cards.Count == 0
            ? Visibility.Visible : Visibility.Collapsed;
        LoadMoreIndicator.Visibility = model.IsLoadingMore ? Visibility.Visible : Visibility.Collapsed;
        ErrorPanel.Visibility = model.HasError ? Visibility.Visible : Visibility.Collapsed;
        ErrorPanel.Title = model.ErrorTitle;
        ErrorPanel.Subtitle = model.ErrorSubtitle;
        ErrorPanel.Glyph = model.IsOffline ? "\uF384" : "\uEBA0";
    }

    public async Task InitialLoadCards()
    {
        _atEnd = false;
        ScrollToOffset(0);
        await ViewModel.LoadCardsAsync();
    }

    private void FilterBtn_Click(object sender, RoutedEventArgs e)
    {
        filterBtnActive = !filterBtnActive;
        FilterPanel.Visibility = filterBtnActive ? Visibility.Visible : Visibility.Collapsed;
        FilterBtn.BorderThickness = new Thickness(filterBtnActive ? 1 : 0);
        FilterBtn.Background = filterBtnActive
            ? (SolidColorBrush)Resources["SimpleCardBackgroundBrush"]
            : new SolidColorBrush(Colors.Transparent);

        if (FilterBtnArrow.RenderTransform is not RotateTransform)
        {
            FilterBtnArrow.RenderTransform = new RotateTransform();
            FilterBtnArrow.RenderTransformOrigin = new Point(0.5, 0.5);
        }
        var rotation = new DoubleAnimation
        {
            From = filterBtnActive ? 0 : 180,
            To = filterBtnActive ? 180 : 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(200)),
        };
        Storyboard.SetTarget(rotation, FilterBtnArrow);
        Storyboard.SetTargetProperty(rotation, "(UIElement.RenderTransform).(RotateTransform.Angle)");
        var storyboard = new Storyboard();
        storyboard.Children.Add(rotation);
        storyboard.Begin();
    }

    private void CardViewControl_Loaded(object sender, RoutedEventArgs e)
    {
        // Returning to a cached page: restore the previous scroll position by item index.
        if (ViewModel?.HasCachedResults == true)
        {
            RestoreScrollPosition();
        }
    }

    // Repeater's top within the scroll content (= header height, incl. expanded filter panel).
    // The ScrollViewer scrolls header + cards, so every card-row offset is shifted by this.
    private double GetRepeaterTop()
    {
        try
        {
            return CardRepeater.TransformToVisual(ScrollContent).TransformPoint(new Point(0, 0)).Y;
        }
        catch
        {
            return 0;
        }
    }

    private async void Scroller_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_restorePending || ViewModel == null)
            return;

        double offset = Scroller.VerticalOffset;
        double scrollable = Scroller.ScrollableHeight;

        _atEnd = scrollable > 0 && offset >= scrollable - EndThreshold;

        // Persist the position only when the view settles: FirstVisibleIndex is consumed
        // on navigation restore and resize anchoring, never per frame, and SaveScrollPosition
        // does TransformToVisual interop + DP reads that are wasted on intermediate ticks.
        // No offset>0 guard: settling at the exact top must save index 0, or a stale deep
        // index would be restored on the next visit (and re-anchored to on window resize).
        if (!e.IsIntermediate && !ViewModel.IsBusy)
        {
            SaveScrollPosition();
        }

        if (
            !ViewModel.IsBusy
            && ViewModel.HasMoreItems
            && scrollable > 0
            && offset >= scrollable - LoadMoreThreshold
        )
        {
            await ViewModel.LoadMoreCardsAsync();
            // If the fling settled while the load was in flight, the settled ViewChanged was
            // swallowed by the ViewModel.IsBusy gate above; capture the final position now.
            // (SaveScrollPosition no-ops if the control was cleaned up during the await.)
            if (!_restorePending && ViewModel != null && Scroller.VerticalOffset > 0)
                SaveScrollPosition();
        }
    }

    // Persist the first visible item's index rather than a pixel offset, so the position stays
    // correct after the column count reflows (window resize, snap, fullscreen).
    private void SaveScrollPosition()
    {
        if (ViewModel == null || CardRepeater.Layout is not VirtualGridLayout layout)
            return;

        double rowPitch = layout.RowPitch;
        if (rowPitch <= 0)
            return;

        int columns =
            layout.LastColumnCount > 0
                ? layout.LastColumnCount
                : layout.GetColumnCountForWidth(Scroller.ViewportWidth);
        // Subtract the header band: rows are measured from the repeater's top, not the viewport's.
        int firstRow = Math.Max(0, (int)((Scroller.VerticalOffset - GetRepeaterTop()) / rowPitch));
        ViewModel.FirstVisibleIndex = firstRow * Math.Max(1, columns);
    }

    private void RestoreScrollPosition()
    {
        if (ViewModel == null || ViewModel.FirstVisibleIndex <= 0)
            return;

        int index = ViewModel.FirstVisibleIndex;
        _restorePending = true;
        int attempts = 0;

        void Apply()
        {
            if (ViewModel == null)
            {
                _restorePending = false;
                return;
            }

            if (CardRepeater.Layout is not VirtualGridLayout layout || layout.RowPitch <= 0)
            {
                if (attempts++ < 10)
                {
                    DispatcherQueue.TryEnqueue(Apply);
                    return;
                }
                _restorePending = false;
                return;
            }

            int columns =
                layout.LastColumnCount > 0
                    ? layout.LastColumnCount
                    : Math.Max(1, layout.GetColumnCountForWidth(Scroller.ViewportWidth));
            double target = GetRepeaterTop() + (index / columns) * layout.RowPitch;

            // The uniform layout reports its full extent after the first measure; wait for it
            // so the target offset is reachable rather than being clamped short.
            if (Scroller.ScrollableHeight + 0.5 < target && attempts++ < 10)
            {
                DispatcherQueue.TryEnqueue(Apply);
                return;
            }

            ScrollToOffset(target);
            _restorePending = false;
        }

        DispatcherQueue.TryEnqueue(Apply);
    }

    // Keep the scroll anchored across responsive reflow: the column count (and therefore the
    // pixel offset of any item) changes with width, so a saved offset would drift. Re-derive it.
    private void Scroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ViewModel == null || CardRepeater.ItemsSource == null)
            return;

        bool wasAtEnd = _atEnd;
        int index = ViewModel.FirstVisibleIndex;
        if (!wasAtEnd && index <= 0)
            return; // already at the top — nothing to preserve

        _restorePending = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (wasAtEnd)
            {
                // Was at the bottom before the resize: stay pinned to the (new) end.
                ScrollToOffset(Scroller.ScrollableHeight);
            }
            else if (CardRepeater.Layout is VirtualGridLayout layout && layout.RowPitch > 0)
            {
                int columns =
                    layout.LastColumnCount > 0
                        ? layout.LastColumnCount
                        : Math.Max(1, layout.GetColumnCountForWidth(Scroller.ViewportWidth));
                ScrollToOffset(GetRepeaterTop() + (index / columns) * layout.RowPitch);
            }

            DispatcherQueue.TryEnqueue(() => _restorePending = false);
        });
    }

    private void ScrollToOffset(double verticalOffset)
    {
        Scroller.ChangeView(null, verticalOffset, null, disableAnimation: true);
    }

    private void CardViewControl_Unloaded(object sender, RoutedEventArgs e) => Cleanup();

    /// <summary>
    /// Idempotent teardown. Called from <see cref="CardViewControl_Unloaded"/> AND from the host
    /// page's OnNavigatedFrom. The page path is the reliable one: WinUI does not guarantee that
    /// Unloaded fires on every navigation, and when it is skipped the repeater stays subscribed
    /// to the singleton ViewModel's Cards.CollectionChanged, which roots this control and leaks it.
    /// </summary>
    public void Cleanup()
    {
        if (_cleaned)
            return;
        _cleaned = true;

        Scroller.ViewChanged -= Scroller_ViewChanged;
        Scroller.SizeChanged -= Scroller_SizeChanged;
        Loaded -= CardViewControl_Loaded;
        Unloaded -= CardViewControl_Unloaded;

        // Saves now happen only on settled scrolls, so navigating away mid-gesture would
        // restore a stale pre-gesture position. Snapshot the live offset here, while the
        // geometry is still intact. offset>0 guard: a spurious Unloaded could read 0 and
        // erase a legitimate saved index.
        if (!_restorePending && !ViewModel.IsBusy && Scroller.VerticalOffset > 0)
            SaveScrollPosition();

        _loadingDots.Stop();
        ViewModel?.CancelPendingWork();

        // Detach the repeater from the (singleton-owned) collection immediately.
        // The repeater binds ItemsSource OneTime, so nulling the ItemsSource dependency
        // property below does NOT propagate to it. Without this explicit detach, the
        // torn-down repeater stays subscribed to the shared ObservableCollection's
        // CollectionChanged event; a later mutation on a fresh page then delivers the
        // event to this disconnected native peer and throws COMException 0x80004005.
        CardRepeater.ItemsSource = null;

        ClearValue(ViewModelProperty);
        ClearValue(ItemsSourceProperty);
    }

    private void ApplyBtn_Click(object sender, RoutedEventArgs e)
    {
        _ = ApplyFilters();
    }

    public async Task ApplyFilters()
    {
        ViewModel.SetFilters(SelectedFilterIndex1, SelectedFilterIndex2);
        await InitialLoadCards();
    }
}
