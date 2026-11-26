#if WINDOWS
using System.Collections;
using System.Collections.Specialized;
using System.Diagnostics;
using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platform;
using Microsoft.UI.Xaml.Markup;
using ProxyGuy.Models;
using ProxyGuy.Services;
using Native = Microsoft.UI.Xaml;
using ScrollMode = Microsoft.UI.Xaml.Controls.ItemsUpdatingScrollMode;

namespace ProxyGuy.Views.Controls;

using Controls = Microsoft.UI.Xaml.Controls;

internal sealed class TrafficViewportHandler : ViewHandler<TrafficViewport, Controls.ListView>
{
    private static readonly Lazy<Native.DataTemplate> Template = new(() => (Native.DataTemplate)XamlReader.Load(
        """<DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"><ContentPresenter HorizontalAlignment="Stretch" /></DataTemplate>"""));
    private readonly Dictionary<Controls.ContentPresenter, RowHost> _active = new();
    private RowIds? _ids;
    private RequestRows? _rows;
    private Controls.ScrollViewer? _scroll;
    private bool _restoringSelection;
    private (long Id, int Index, double Relative, double Height, long Input, long Reset)? _anchor;
    private bool _reanchorQueued;
    private long _lastUserInput;
    private long _lastProgrammatic;
    private double _lastOffset;
    private WorkspaceMetrics? _presentationMetrics;
    private long _presentationStarted, _lastRowCreate, _lastRowRebind;
    private bool _presentationPending;

    public TrafficViewportHandler() : base(ViewMapper) { }

    protected override Controls.ListView CreatePlatformView()
    {
        var itemStyle = new Native.Style(typeof(Controls.ListViewItem));
        itemStyle.Setters.Add(new Native.Setter(Controls.Control.PaddingProperty, new Native.Thickness(0)));
        itemStyle.Setters.Add(new Native.Setter(Controls.Control.MinHeightProperty, 28d));
        itemStyle.Setters.Add(new Native.Setter(Controls.Control.HorizontalContentAlignmentProperty, Native.HorizontalAlignment.Stretch));
        var list = new Controls.ListView
        {
            SelectionMode = Controls.ListViewSelectionMode.Multiple,
            ItemContainerStyle = itemStyle,
            ItemTemplate = Template.Value,
            Padding = new Native.Thickness(0)
        };
        Native.Automation.AutomationProperties.SetAutomationId(list, "TrafficRequests");
        Native.Automation.AutomationProperties.SetName(list, "Traffic requests");
        Controls.ScrollViewer.SetHorizontalScrollBarVisibility(list, Controls.ScrollBarVisibility.Disabled);
        return list;
    }

    protected override void ConnectHandler(Controls.ListView platformView)
    {
        base.ConnectHandler(platformView);
        platformView.ContainerContentChanging += BindContainer;
        platformView.SelectionChanged += SelectionChanged;
        platformView.Loaded += Loaded;
        platformView.AddHandler(Native.UIElement.PointerWheelChangedEvent, new Native.Input.PointerEventHandler(PointerInput), true);
        platformView.AddHandler(Native.UIElement.PointerPressedEvent, new Native.Input.PointerEventHandler(PointerInput), true);
        platformView.AddHandler(Native.UIElement.PointerMovedEvent, new Native.Input.PointerEventHandler(PointerDrag), true);
        platformView.PreviewKeyDown += KeyInput;
        SetItems(VirtualView.Items);
    }

    protected override void DisconnectHandler(Controls.ListView platformView)
    {
        platformView.ContainerContentChanging -= BindContainer;
        platformView.SelectionChanged -= SelectionChanged;
        platformView.Loaded -= Loaded;
        platformView.RemoveHandler(Native.UIElement.PointerWheelChangedEvent, new Native.Input.PointerEventHandler(PointerInput));
        platformView.RemoveHandler(Native.UIElement.PointerPressedEvent, new Native.Input.PointerEventHandler(PointerInput));
        platformView.RemoveHandler(Native.UIElement.PointerMovedEvent, new Native.Input.PointerEventHandler(PointerDrag));
        platformView.PreviewKeyDown -= KeyInput;
        DetachPresentation();
        _presentationMetrics = null;
        if (_scroll != null) _scroll.ViewChanged -= ViewChanged;
        _scroll = null;
        SetItems(null);
        base.DisconnectHandler(platformView);
    }

    internal void SetItems(RequestRows? rows)
    {
        if (ReferenceEquals(rows, _rows)) return;
        foreach (var (host, slot) in _active)
        {
            Release(slot);
            slot.Row.Parent = null;
            host.Content = null;
            host.Tag = null;
        }
        _active.Clear();
        _ids?.Dispose();
        _rows = rows;
        _ids = rows is null ? null : new RowIds(rows);
        _restoringSelection = true;
        try { PlatformView.ItemsSource = _ids; }
        finally { _restoringSelection = false; }
    }

    private void BindContainer(Controls.ListViewBase sender, Controls.ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is not Controls.ContentPresenter host)
        {
            if (!args.InRecycleQueue && args.Phase == 0) args.RegisterUpdateCallback(BindContainer);
            return;
        }
        if (args.InRecycleQueue)
        {
            if (_active.Remove(host, out var recycled)) Release(recycled);
            return;
        }
        if (_rows is not { } rows || args.Item is not long id || rows.IndexOf(id) is var index && index < 0) return;
        if (host.Tag is not RowHost slot)
        {
            var sampled = StartRowSample(ref _lastRowCreate);
            if (VirtualView.RowTemplate?.CreateContent() is not View row) return;
            row.Parent = VirtualView;
            slot = new(row);
            host.Tag = slot;
            host.Content = row.ToPlatform(MauiContext!);
            if (sampled != 0) _presentationMetrics!.Elapsed(WorkspaceMeasure.RowCreate, sampled);
        }
        if (slot.Model?.Id != id)
        {
            var sampled = StartRowSample(ref _lastRowRebind);
            Release(slot);
            var model = rows.ModelAt(index);
            slot.Model = model;
            rows.Retain(model);
            slot.Row.BindingContext = model;
            if (sampled != 0) _presentationMetrics!.Elapsed(WorkspaceMeasure.RowRebind, sampled);
        }
        _active[host] = slot;
        args.Handled = true;
    }

    private long StartRowSample(ref long last)
    {
        if (_presentationMetrics is null) return 0;
        var now = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(last, now).TotalMilliseconds < 250) return 0;
        return last = now;
    }

    internal void SamplePresentation(WorkspaceMetrics metrics)
    {
        _presentationMetrics = metrics;
        var now = Stopwatch.GetTimestamp();
        if (_presentationPending || Stopwatch.GetElapsedTime(_presentationStarted, now).TotalMilliseconds < 250) return;
        _presentationStarted = now;
        _presentationPending = true;
        PlatformView.LayoutUpdated += PresentationLayout;
        Native.Media.CompositionTarget.Rendering += PresentationRendering;
    }

    private void PresentationLayout(object? sender, object args)
    {
        PlatformView.LayoutUpdated -= PresentationLayout;
        _presentationMetrics?.Elapsed(WorkspaceMeasure.LayoutCallback, _presentationStarted);
    }

    private void PresentationRendering(object? sender, object args)
    {
        DetachPresentation();
        _presentationMetrics?.Elapsed(WorkspaceMeasure.CompositionCallback, _presentationStarted);
    }

    private void DetachPresentation()
    {
        if (!_presentationPending) return;
        _presentationPending = false;
        PlatformView.LayoutUpdated -= PresentationLayout;
        Native.Media.CompositionTarget.Rendering -= PresentationRendering;
    }

    private void Release(RowHost host)
    {
        if (host.Model is { } model) _rows?.Release(model);
        host.Model = null;
        host.Row.BindingContext = null;
    }

    private void SelectionChanged(object sender, Controls.SelectionChangedEventArgs args)
    {
        if (_restoringSelection) return;
        VirtualView.ReportSelection(PlatformView.SelectedItems.OfType<long>().ToArray());
    }

    internal void RestoreSelection(IReadOnlyList<long> ids)
    {
        if (_rows is not { } rows) return;
        _restoringSelection = true;
        try
        {
            PlatformView.SelectedItems.Clear();
            foreach (var id in ids)
                if (rows.IndexOf(id) >= 0) PlatformView.SelectedItems.Add(id);
        }
        finally { _restoringSelection = false; }
    }

    private void Loaded(object sender, Native.RoutedEventArgs e)
    {
        if (_scroll == null && FindScroll(PlatformView) is { } scroll)
        {
            _scroll = scroll;
            _lastOffset = scroll.VerticalOffset;
            scroll.ViewChanged += ViewChanged;
        }
        if (PlatformView.ItemsPanelRoot is Controls.ItemsStackPanel panel) panel.ItemsUpdatingScrollMode = ScrollMode.KeepItemsInView;
    }

    private static Controls.ScrollViewer? FindScroll(Native.DependencyObject current)
    {
        if (current is Controls.ScrollViewer scroll) return scroll;
        for (int i = 0, count = Native.Media.VisualTreeHelper.GetChildrenCount(current); i < count; i++)
            if (FindScroll(Native.Media.VisualTreeHelper.GetChild(current, i)) is { } found) return found;
        return null;
    }

    private void PointerInput(object sender, Native.Input.PointerRoutedEventArgs e) => _lastUserInput = Stopwatch.GetTimestamp();
    private void PointerDrag(object sender, Native.Input.PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(PlatformView).Properties.IsLeftButtonPressed) _lastUserInput = Stopwatch.GetTimestamp();
    }
    private void KeyInput(object sender, Native.Input.KeyRoutedEventArgs e)
    {
        if (e.Key is Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down or Windows.System.VirtualKey.Home or
            Windows.System.VirtualKey.End or Windows.System.VirtualKey.PageUp or Windows.System.VirtualKey.PageDown)
            _lastUserInput = Stopwatch.GetTimestamp();
    }

    private void ViewChanged(object? sender, Controls.ScrollViewerViewChangedEventArgs e)
    {
        if (_scroll is not { } scroll) return;
        var offset = scroll.VerticalOffset;
        if (offset < _lastOffset && _lastUserInput > _lastProgrammatic && Stopwatch.GetElapsedTime(_lastUserInput).TotalMilliseconds < 450)
            VirtualView.ReportUserScroll();
        _lastOffset = offset;
    }

    internal void Scroll(int index, bool end)
    {
        if (_rows is not { } rows || (uint)index >= (uint)rows.Count) return;
        _anchor = null;
        _lastProgrammatic = Stopwatch.GetTimestamp();
        if (end && _scroll is { } scroll && index == rows.Count - 1)
            scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
        else PlatformView.ScrollIntoView(rows.At(index).Sequence,
            end ? Controls.ScrollIntoViewAlignment.Default : Controls.ScrollIntoViewAlignment.Leading);
    }

    internal void SaveAnchor()
    {
        if (_reanchorQueued || _rows is not { } rows || _scroll is not { } scroll ||
            PlatformView.ItemsPanelRoot is not Controls.ItemsStackPanel panel || (uint)panel.FirstVisibleIndex >= (uint)rows.Count) return;
        var first = panel.FirstVisibleIndex;
        if (PlatformView.ContainerFromIndex(first) is not Native.FrameworkElement container || container.ActualHeight <= 0) return;
        var relative = container.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
        _anchor = (rows.At(first).Sequence, first, relative, container.ActualHeight, _lastUserInput, rows.ResetVersion);
    }

    internal void RestoreAnchor()
    {
        if (_anchor == null || _reanchorQueued) return;
        // Appends and revised cells below the viewport do not move its anchor. In particular,
        // never cancel a concurrent wheel, scrollbar, keyboard or UI Automation scroll for them.
        if (_anchor is { } unchanged && _rows is { } same && unchanged.Reset == same.ResetVersion &&
            same.IndexOf(unchanged.Id) == unchanged.Index)
        {
            _anchor = null;
            return;
        }
        _reanchorQueued = true;
        if (!PlatformView.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _reanchorQueued = false;
            var pending = _anchor;
            _anchor = null;
            if (pending is not { } anchor || anchor.Input != _lastUserInput || _rows is not { } rows || _scroll is not { } scroll) return;
            var index = rows.AnchorIndex(anchor.Id, anchor.Index);
            if (index < 0 || PlatformView.ItemsPanelRoot is not Controls.ItemsStackPanel panel) return;
            var current = panel.FirstVisibleIndex;
            if (current == index) return;
            // KeepItemsInView may retain either the old numeric position or the old ID during
            // incremental layout. Movement outside that interval (including UIA scrolling) wins.
            if (anchor.Reset == rows.ResetVersion && current >= 0 &&
                (current < Math.Min(anchor.Index, index) || current > Math.Max(anchor.Index, index))) return;
            _lastProgrammatic = Stopwatch.GetTimestamp();
            if (PlatformView.ContainerFromIndex(index) is Native.FrameworkElement realized)
            {
                var y = realized.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                scroll.ChangeView(null, Math.Max(0, scroll.VerticalOffset + y - anchor.Relative), null, true);
            }
            else scroll.ChangeView(null, Math.Max(0, index * anchor.Height - anchor.Relative), null, true);
        })) _reanchorQueued = false;
    }

    private sealed class RowHost(View row)
    {
        internal View Row { get; } = row;
        internal RequestItem? Model;
    }

    // ItemsSource carries IDs only. Even WinUI selection or enumeration of all items cannot
    // instantiate a model, put captured bodies in native collection caches, or run a row template.
    private sealed class RowIds : IList, INotifyCollectionChanged, IDisposable
    {
        private readonly RequestRows _rows;
        internal RowIds(RequestRows rows) { _rows = rows; rows.IndexChanged += Changed; }
        public event NotifyCollectionChangedEventHandler? CollectionChanged;
        private void Changed(NotifyCollectionChangedAction action, int index, long id) => CollectionChanged?.Invoke(this,
            action == NotifyCollectionChangedAction.Reset ? new(action) : new(action, id, index));
        public int Count => _rows.Count;
        public object? this[int index] { get => _rows.At(index).Sequence; set => throw new NotSupportedException(); }
        public int IndexOf(object? value) => value is long id ? _rows.IndexOf(id) : -1;
        public bool Contains(object? value) => IndexOf(value) >= 0;
        public IEnumerator GetEnumerator() { for (int i = 0; i < Count; i++) yield return _rows.At(i).Sequence; }
        public void CopyTo(Array array, int index) { for (int i = 0; i < Count; i++) array.SetValue(_rows.At(i).Sequence, index + i); }
        public bool IsFixedSize => false;
        public bool IsReadOnly => true;
        public bool IsSynchronized => false;
        public object SyncRoot => this;
        public int Add(object? value) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();
        public void Insert(int index, object? value) => throw new NotSupportedException();
        public void Remove(object? value) => throw new NotSupportedException();
        public void RemoveAt(int index) => throw new NotSupportedException();
        public void Dispose() => _rows.IndexChanged -= Changed;
    }
}
#endif
