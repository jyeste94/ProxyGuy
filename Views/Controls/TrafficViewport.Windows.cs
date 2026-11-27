#if WINDOWS
using System.Collections;
using System.Collections.Specialized;
using System.Diagnostics;
using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platform;
using Microsoft.UI.Xaml.Markup;
using ProxyGuy.Models;
using ProxyGuy.Services;
using ProxyGuy.ViewModels;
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
    private Controls.ItemsStackPanel? _panel;
    private bool _restoringSelection;
    private Anchor? _anchor;
    private long _inputId, _restoreTicket, _followingId;
    private long _lastUserInput, _lastProgrammatic, _lastViewSample;
    private double _lastOffset;
    private WorkspaceMetrics? _presentationMetrics;
    private long _presentationStarted, _lastRowCreate, _lastRowRebind;
    private bool _presentationPending;

    private readonly record struct Anchor(long Id, int Index, double Relative, long Input, long Reset, long Generation);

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
        if (_scroll is { } scroll)
        {
            scroll.ViewChanging -= ViewChanging;
            scroll.ViewChanged -= ViewChanged;
        }
        _scroll = null;
        _panel = null;
        SetItems(null);
        base.DisconnectHandler(platformView);
    }

    internal void SetItems(RequestRows? rows)
    {
        if (ReferenceEquals(rows, _rows)) return;
        _anchor = null;
        _restoreTicket++;
        _followingId = 0;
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
            if (IdentifyRows) Native.Automation.AutomationProperties.SetAutomationId(args.ItemContainer, "");
            if (_active.Remove(host, out var recycled)) Release(recycled);
            return;
        }
        if (_rows is not { } rows || args.Item is not long id || rows.IndexOf(id) is var index && index < 0) return;
        if (_panel is null) EnsurePanel();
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
            if (IdentifyRows)
                Native.Automation.AutomationProperties.SetAutomationId(args.ItemContainer,
                    "TrafficRow-" + id.ToString(System.Globalization.CultureInfo.InvariantCulture));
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

    private bool IdentifyRows => VirtualView.BindingContext is MainViewModel { Metrics.Viewport: not null };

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
        Trace("sample");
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
        if (_restoringSelection || VirtualView.BindingContext is MainViewModel { IsProjecting: true }) return;
        long? newest = args.AddedItems.Count > 0 && args.AddedItems[^1] is long added ? added : null;
        VirtualView.ReportSelection(PlatformView.SelectedItems.OfType<long>().ToArray(), newest);
        Trace("selection");
    }

    internal void RestoreSelection(IReadOnlyList<long> ids)
    {
        if (_rows is not { } rows) return;
        var selected = PlatformView.SelectedItems;
        if (selected.Count == ids.Count && selected.OfType<long>().SequenceEqual(ids)) return;
        _restoringSelection = true;
        try
        {
            var missing = ids.ToHashSet();
            for (var i = selected.Count - 1; i >= 0; i--)
                if (selected[i] is not long id || !missing.Remove(id)) selected.RemoveAt(i);
            foreach (var id in ids)
                if (missing.Contains(id) && rows.IndexOf(id) >= 0) selected.Add(id);
        }
        finally { _restoringSelection = false; }
    }

    private void Loaded(object sender, Native.RoutedEventArgs e)
    {
        if (_scroll == null && FindScroll(PlatformView) is { } scroll)
        {
            _scroll = scroll;
            _lastOffset = scroll.VerticalOffset;
            scroll.ViewChanging += ViewChanging;
            scroll.ViewChanged += ViewChanged;
        }
        EnsurePanel();
    }

    private void EnsurePanel()
    {
        // The panel may not exist at Loaded; the first realized container is another opportunity.
        if (PlatformView.ItemsPanelRoot is not Controls.ItemsStackPanel panel || ReferenceEquals(_panel, panel)) return;
        _panel = panel;
        panel.ItemsUpdatingScrollMode = ScrollMode.KeepItemsInView;
    }

    private static Controls.ScrollViewer? FindScroll(Native.DependencyObject current)
    {
        if (current is Controls.ScrollViewer scroll) return scroll;
        for (int i = 0, count = Native.Media.VisualTreeHelper.GetChildrenCount(current); i < count; i++)
            if (FindScroll(Native.Media.VisualTreeHelper.GetChild(current, i)) is { } found) return found;
        return null;
    }

    private void UserInput()
    {
        _inputId++;
        _lastUserInput = Stopwatch.GetTimestamp();
        Trace("input", _anchor);
    }

    private void PointerInput(object sender, Native.Input.PointerRoutedEventArgs e) => UserInput();
    private void PointerDrag(object sender, Native.Input.PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(PlatformView).Properties.IsLeftButtonPressed) UserInput();
    }
    private void KeyInput(object sender, Native.Input.KeyRoutedEventArgs e)
    {
        if (e.Key is Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down or Windows.System.VirtualKey.Home or
            Windows.System.VirtualKey.End or Windows.System.VirtualKey.PageUp or Windows.System.VirtualKey.PageDown)
            UserInput();

        if (e.Key is not (Windows.System.VirtualKey.PageUp or Windows.System.VirtualKey.PageDown) ||
            _scroll is not { } scroll || scroll.ViewportHeight <= 0) return;

        // ListView's page keys can move focus within realized rows without moving the viewport.
        // Treat a page as geometry, not as a change to the selected exchange.
        var offset = scroll.VerticalOffset;
        var delta = e.Key == Windows.System.VirtualKey.PageUp ? -scroll.ViewportHeight : scroll.ViewportHeight;
        var target = Math.Clamp(offset + delta, 0, scroll.ScrollableHeight);
        if (Math.Abs(target - offset) > .5)
            e.Handled = scroll.ChangeView(null, target, null, disableAnimation: true);
    }

    private void ViewChanging(object? sender, Controls.ScrollViewerViewChangingEventArgs e)
    {
        // UIA scrollbar commands need not raise a routed pointer/key event.
        if (Math.Abs(e.NextView.VerticalOffset - _lastOffset) > 1 &&
            Stopwatch.GetElapsedTime(_lastProgrammatic).TotalMilliseconds > 100)
            _restoreTicket++;
    }

    private void ViewChanged(object? sender, Controls.ScrollViewerViewChangedEventArgs e)
    {
        if (_scroll is not { } scroll) return;
        var offset = scroll.VerticalOffset;
        if (_followingId != 0 && Math.Abs(offset - _lastOffset) > .5 && _lastUserInput > _lastProgrammatic &&
            Stopwatch.GetElapsedTime(_lastUserInput).TotalMilliseconds < 500 && _rows is { } rows && _panel is { } panel)
        {
            var latest = rows.IndexOf(_followingId);
            if (latest >= 0 && (latest < panel.FirstVisibleIndex || latest > panel.LastVisibleIndex))
            {
                _followingId = 0;
                VirtualView.ReportUserScroll();
            }
        }
        _lastOffset = offset;
        if (!e.IsIntermediate && Stopwatch.GetElapsedTime(_lastViewSample).TotalMilliseconds >= 200)
        {
            _lastViewSample = Stopwatch.GetTimestamp();
            Trace("view");
        }
    }

    internal void Scroll(int index, bool end, bool follow)
    {
        if (_rows is not { } rows || (uint)index >= (uint)rows.Count) return;
        _anchor = null;
        _restoreTicket++;
        var id = rows.At(index).Sequence;
        _followingId = follow ? id : 0;
        if (follow && (_panel is { } panel && index >= panel.FirstVisibleIndex && index <= panel.LastVisibleIndex ||
            Stopwatch.GetElapsedTime(_lastUserInput).TotalMilliseconds < 120)) return;
        _lastProgrammatic = Stopwatch.GetTimestamp();
        PlatformView.ScrollIntoView(id, end ? Controls.ScrollIntoViewAlignment.Default : Controls.ScrollIntoViewAlignment.Leading);
        Trace(follow ? "follow" : "jump");
    }

    internal void SaveAnchor()
    {
        _anchor = null;
        if (_rows is not { } rows || _scroll is not { } scroll || _panel is not { } panel ||
            VisibleContainer(rows, panel.FirstVisibleIndex) is not { } visible) return;
        _anchor = new(visible.Id, panel.FirstVisibleIndex,
            RelativeOffset(visible.Container, scroll), _inputId, rows.ResetVersion, rows.Generation);
    }

    internal void RestoreAnchor()
    {
        var pending = _anchor;
        _anchor = null;
        if (pending is not { } anchor || _rows is not { } rows) return;
        // WinUI handles incremental changes. Only a reset discards its native visual anchor.
        if (anchor.Reset == rows.ResetVersion) return;
        var version = rows.ProjectionVersion;
        var ticket = ++_restoreTicket;
        if (anchor.Generation != rows.Generation)
        {
            Trace("anchor-generation", anchor);
            return;
        }
        PlatformView.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (ticket != _restoreTicket || anchor.Input != _inputId || !ReferenceEquals(_rows, rows) ||
                version != rows.ProjectionVersion || _scroll is not { } scroll || _panel is null)
            {
                Trace("anchor-stale", anchor);
                return;
            }
            var index = rows.AnchorIndex(anchor.Id, anchor.Index);
            if (index < 0) { Trace("anchor-empty", anchor); return; }
            if (VisibleContainer(rows, index) is { } realized)
            {
                var delta = RelativeOffset(realized.Container, scroll) - anchor.Relative;
                if (Math.Abs(delta) <= .5) { Trace("anchor-native", anchor); return; }
                var target = Math.Clamp(scroll.VerticalOffset + delta, 0, scroll.ScrollableHeight);
                if (Math.Abs(target - scroll.VerticalOffset) <= .5) { Trace("anchor-edge", anchor); return; }
                _lastProgrammatic = Stopwatch.GetTimestamp();
                Trace(scroll.ChangeView(null, target, null, true) ? "anchor-applied" : "anchor-no-change", anchor);
            }
            else
            {
                _lastProgrammatic = Stopwatch.GetTimestamp();
                PlatformView.ScrollIntoView(rows.At(index).Sequence, Controls.ScrollIntoViewAlignment.Leading);
                Trace("anchor-applied", anchor);
            }
        });
    }

    private (long Id, Native.FrameworkElement Container)? VisibleContainer(RequestRows rows, int index) =>
        (uint)index < (uint)rows.Count && PlatformView.ContainerFromIndex(index) is Native.FrameworkElement { IsLoaded: true } container &&
        PlatformView.ItemFromContainer(container) is long id && id == rows.At(index).Sequence
            ? (id, container) : null;

    private static double RelativeOffset(Native.FrameworkElement container, Controls.ScrollViewer scroll) =>
        container.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;

    private void Trace(string reason, Anchor? anchor = null)
    {
        if (_presentationMetrics?.Viewport is not { } journal || _rows is not { } rows ||
            _scroll is not { } scroll || _panel is not { } panel || VirtualView.BindingContext is not MainViewModel vm) return;
        var firstIndex = panel.FirstVisibleIndex;
        var lastIndex = panel.LastVisibleIndex;
        var first = VisibleContainer(rows, firstIndex);
        var last = VisibleContainer(rows, lastIndex);
        journal.Record(new(Stopwatch.GetTimestamp(), reason, first?.Id, last?.Id, firstIndex, lastIndex,
            first is { } top ? RelativeOffset(top.Container, scroll) : null, scroll.VerticalOffset, scroll.ScrollableHeight,
            scroll.ViewportHeight, anchor?.Id, anchor?.Relative, _inputId, rows.ProjectionVersion, rows.Generation,
            vm.EvictedRequests, vm.FollowLive, vm.CurrentRequest?.Id, vm.SelectedIds.Count));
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
