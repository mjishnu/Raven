using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Raven.ViewModels;
using Windows.Foundation;

namespace Raven.Views.Shared;

public sealed partial class CardViewControl : UserControl
{
    #region Fields
    // Suppresses scroll-position saves while we programmatically restore/anchor the view.
    private bool _restorePending;
    private bool _cleaned;
    private bool _fillingViewport;
    private bool _viewportFillQueued;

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
        new PropertyMetadata(null, (sender, args) =>
        {
            var control = (CardViewControl)sender;
            if (args.OldValue is CardListViewModel oldModel)
                oldModel.PropertyChanged -= control.ViewModel_PropertyChanged;
            if (args.NewValue is CardListViewModel newModel)
                newModel.PropertyChanged += control.ViewModel_PropertyChanged;
            control.QueueViewportFill();
        })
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

    public string HeaderText
    {
        get => (string)GetValue(HeaderTextProperty);
        set => SetValue(HeaderTextProperty, value);
    }
    #endregion

    private void Card_Invoked(object sender, RoutedEventArgs e)
    {
        if (sender is CardTile { Card: { } card })
            _ = ViewModel.OpenProductAsync(card.ProductId, card.InstallerType);
    }

    private async Task ReloadAsync()
    {
        ScrollToOffset(0);
        await ViewModel.LoadCardsAsync();
    }

    private void CardViewControl_Loaded(object sender, RoutedEventArgs e)
    {
        // Returning to a cached page: restore the previous scroll position by item index.
        if (ViewModel?.HasCachedResults == true)
        {
            RestoreScrollPosition();
        }
        QueueViewportFill();
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(CardListViewModel.IsBusy) && ViewModel is { IsBusy: false })
            QueueViewportFill();
    }

    private void Scroller_SizeChanged(object sender, SizeChangedEventArgs args) => QueueViewportFill();

    private void QueueViewportFill()
    {
        if (_cleaned || _fillingViewport || _viewportFillQueued) return;
        _viewportFillQueued = true;
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            _viewportFillQueued = false;
            await FillViewportAsync();
        }))
            _viewportFillQueued = false;
    }

    private async Task FillViewportAsync()
    {
        if (_cleaned || _fillingViewport || _restorePending || !IsLoaded) return;
        _fillingViewport = true;
        try
        {
            Scroller.UpdateLayout();
            while (!_cleaned && !_restorePending && ViewModel is { HasMoreItems: true, IsBusy: false } model
                && Scroller.ScrollableHeight <= LoadMoreThreshold)
            {
                var count = model.Cards.Count;
                await model.LoadMoreCardsAsync();
                if (_cleaned || !ReferenceEquals(model, ViewModel) || model.Cards.Count == count) break;
                Scroller.UpdateLayout();
            }
        }
        finally { _fillingViewport = false; }
    }

    private async void Scroller_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_restorePending || ViewModel == null)
            return;

        double offset = Scroller.VerticalOffset;
        double scrollable = Scroller.ScrollableHeight;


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

    // Save the first realized card intersecting the viewport. No layout-specific row math.
    private void SaveScrollPosition()
    {
        if (_cleaned || ViewModel is null) return;
        var first = int.MaxValue;
        for (var child = 0; child < VisualTreeHelper.GetChildrenCount(CardRepeater); child++)
        {
            if (VisualTreeHelper.GetChild(CardRepeater, child) is not FrameworkElement element)
                continue;
            var index = CardRepeater.GetElementIndex(element);
            if (index < 0) continue;
            var bounds = element.TransformToVisual(Scroller).TransformBounds(
                new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            if (bounds.Bottom > 0 && bounds.Top < Scroller.ViewportHeight)
                first = Math.Min(first, index);
        }
        ViewModel.FirstVisibleIndex = first == int.MaxValue ? 0 : first;
    }

    private void RestoreScrollPosition()
    {
        if (ViewModel is not { FirstVisibleIndex: > 0 } model || model.Cards.Count == 0)
            return;
        _restorePending = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_cleaned && CardRepeater.ItemsSource is not null)
            {
                var element = CardRepeater.GetOrCreateElement(Math.Min(model.FirstVisibleIndex, model.Cards.Count - 1));
                CardRepeater.UpdateLayout();
                element.StartBringIntoView(new BringIntoViewOptions
                {
                    VerticalAlignmentRatio = 0,
                    AnimationDesired = false,
                });
            }
            DispatcherQueue.TryEnqueue(() =>
            {
                _restorePending = false;
                QueueViewportFill();
            });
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

        Scroller.ViewChanged -= Scroller_ViewChanged;
        Scroller.SizeChanged -= Scroller_SizeChanged;
        Loaded -= CardViewControl_Loaded;
        Unloaded -= CardViewControl_Unloaded;

        // Saves now happen only on settled scrolls, so navigating away mid-gesture would
        // restore a stale pre-gesture position. Snapshot the live offset here, while the
        // geometry is still intact. offset>0 guard: a spurious Unloaded could read 0 and
        // erase a legitimate saved index.
        if (!_restorePending && ViewModel is { IsBusy: false } && Scroller.VerticalOffset > 0)
            SaveScrollPosition();

        _cleaned = true;
        ViewModel?.CancelPendingWork();

        Bindings.StopTracking();
        CardRepeater.ItemsSource = null;
        FilterBox1.ItemsSource = null;
        FilterBox2.ItemsSource = null;
        ClearValue(ViewModelProperty);
    }

    private async void ApplyBtn_Click(object sender, RoutedEventArgs e) => await ReloadAsync();
}
