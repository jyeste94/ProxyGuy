using ProxyGuy.Models;
using ProxyGuy.Services;

namespace ProxyGuy.Views.Controls;

internal sealed partial class TrafficViewport : ContentView
{
    public static readonly BindableProperty ItemsProperty = BindableProperty.Create(nameof(Items), typeof(RequestRows),
        typeof(TrafficViewport), propertyChanged: static (view, _, _) => ((TrafficViewport)view).UpdateItems());
    private DataTemplate? _rowTemplate;
#if !WINDOWS
    private readonly CollectionView _fallback = new()
    {
        SelectionMode = SelectionMode.Multiple,
        ItemSizingStrategy = ItemSizingStrategy.MeasureFirstItem,
        ItemsUpdatingScrollMode = ItemsUpdatingScrollMode.KeepScrollOffset
    };
    private int _firstVisible;
    private long? _anchor;
#endif

    public TrafficViewport()
    {
#if !WINDOWS
        _fallback.SelectionChanged += (_, e) => SelectionChanged?.Invoke(
            e.CurrentSelection.OfType<RequestItem>().Select(r => r.Id).ToArray(), e.CurrentSelection.OfType<RequestItem>().LastOrDefault()?.Id);
        _fallback.Scrolled += (_, e) =>
        {
            _firstVisible = e.FirstVisibleItemIndex;
            if (e.VerticalDelta < 0 && e.LastVisibleItemIndex < (Items?.Count ?? 0) - 1) UserScrolledBack?.Invoke();
        };
        Content = _fallback;
#endif
    }

    public RequestRows? Items { get => (RequestRows?)GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }
    public DataTemplate? RowTemplate
    {
        get => _rowTemplate;
        set
        {
            _rowTemplate = value;
#if !WINDOWS
            _fallback.ItemTemplate = value;
#endif
        }
    }

    internal event Action<IReadOnlyList<long>, long?>? SelectionChanged;
    internal event Action? UserScrolledBack;

    private void UpdateItems()
    {
#if WINDOWS
        (Handler as TrafficViewportHandler)?.SetItems(Items);
#else
        _fallback.ItemsSource = Items;
#endif
    }

    internal void Jump(int index, bool end, bool follow = false)
    {
        if (index < 0) return;
#if WINDOWS
        (Handler as TrafficViewportHandler)?.Scroll(index, end, follow);
#else
        _fallback.ScrollTo(index, position: end ? ScrollToPosition.End : ScrollToPosition.Start, animate: false);
#endif
    }

    internal void RestoreSelection(IReadOnlyList<long> ids)
    {
#if WINDOWS
        (Handler as TrafficViewportHandler)?.RestoreSelection(ids);
#else
        if (Items is { } rows)
            _fallback.UpdateSelectedItems(ids.Select(rows.IndexOf).Where(i => i >= 0).Select(i => (object)rows.ModelAt(i)).ToList());
#endif
    }

    internal void SaveAnchor()
    {
#if WINDOWS
        (Handler as TrafficViewportHandler)?.SaveAnchor();
#else
        _anchor = Items is { } rows && (uint)_firstVisible < (uint)rows.Count ? rows.At(_firstVisible).Sequence : null;
#endif
    }

    internal void RestoreAnchor()
    {
#if WINDOWS
        (Handler as TrafficViewportHandler)?.RestoreAnchor();
#else
        if (_anchor is { } id && Items is { } rows)
        {
            var index = rows.AnchorIndex(id, _firstVisible);
            if (index >= 0 && index != _firstVisible) Jump(index, false);
        }
        _anchor = null;
#endif
    }

#if WINDOWS
    internal void ReportSelection(IReadOnlyList<long> ids, long? newest) => SelectionChanged?.Invoke(ids, newest);
    internal void ReportUserScroll() => UserScrolledBack?.Invoke();
#endif
}
