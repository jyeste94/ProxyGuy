using System.Globalization;
using System.Runtime.CompilerServices;
using ProxyGuy.Models;
using ProxyGuy.Services;

namespace ProxyGuy.Views.Controls;

public partial class RequestTable
{
    private sealed record Column(string Key, string Title, string Property, double Width);
    private sealed class RowLayout(Dictionary<string, View> cells)
    {
        public Dictionary<string, View> Cells { get; } = cells;
        public int Version = -1;
    }

    private static readonly Column[] Columns =
    [
        new("ID", "ID", nameof(RequestItem.Id), 48),
        new("Method", "Method", nameof(RequestItem.Method), 62),
        new("Host", "Host", nameof(RequestItem.Host), 122),
        new("Path", "Path / query", nameof(RequestItem.Path), 0),
        new("Code", "Code", nameof(RequestItem.Code), 54),
        new("Duration", "Duration", nameof(RequestItem.Duration), 78),
        new("Size", "Response bytes", nameof(RequestItem.Size), 94),
        new("Pin", "Pin", nameof(RequestItem.RequestLabel), 32),
        new("Status", "Status", nameof(RequestItem.Status), 108),
        new("Protocol", "Protocol", nameof(RequestItem.Protocol), 82),
        new("ContentType", "Content-Type", nameof(RequestItem.ContentType), 128),
        new("RequestSize", "Request bytes", nameof(RequestItem.RequestSize), 98),
        new("Time", "Started", nameof(RequestItem.Time), 104),
        new("TTFB", "To headers", nameof(RequestItem.Ttfb), 88),
        new("Tool", "Tool", nameof(RequestItem.Tool), 84)
    ];
    private const int CoreColumns = 8;
    private const int MinimumFlexWidth = 136;
    private readonly ConditionalWeakTable<Grid, RowLayout> _cellLayouts = new();
    private readonly HashSet<Grid> _visibleRows = [];
    internal int RealizedRowCount => _visibleRows.Count;
    private List<TrafficColumnPreference> _layout = DefaultLayout();
    private Dictionary<string, View>? _headingCells;
    private bool _columnsLoaded;
    private int _columnVersion;
    private double _horizontalOffset;
    private double _contentWidth;

    private static List<TrafficColumnPreference> DefaultLayout() => Columns.Select((c, i) => new TrafficColumnPreference(c.Key, c.Width, i < CoreColumns)).ToList();

    internal void LoadColumnPreferences()
    {
        if (_columnsLoaded) return;
        _columnsLoaded = true;
        _headingCells = InitialCells(ColumnHeader);
        var defaults = DefaultLayout().ToDictionary(c => c.Key, StringComparer.Ordinal);
        _layout.Clear();
        foreach (var stored in UiPreferences.Current.TrafficColumns ?? [])
        {
            if (stored is null || stored.Key == null || !defaults.Remove(stored.Key, out var fallback)) continue;
            var width = stored.Width;
            _layout.Add(stored with { Width = (stored.Key == "Path" && width == 0) || width is >= 32 and <= 800 ? width : fallback.Width });
        }
        _layout.AddRange(defaults.Values);
        if (!_layout.Any(c => c.Visible)) _layout = DefaultLayout();
        RefreshColumns(persist: false);
    }

    private void ToggleColumns(object? sender, EventArgs e)
    {
        ColumnSettings.IsVisible = !ColumnSettings.IsVisible;
        if (ColumnPicker.SelectedIndex < 0) ColumnPicker.SelectedIndex = 0;
    }

    private void OnColumnPickerChanged(object? sender, EventArgs e)
    {
        if (ColumnPicker.SelectedIndex < 0) return;
        var selected = _layout[ColumnPicker.SelectedIndex];
        ColumnWidthEntry.Text = selected.Width == 0 ? "" : selected.Width.ToString(CultureInfo.CurrentCulture);
        ColumnWidthEntry.Placeholder = selected.Key == "Path" ? "Auto" : "Width";
        ToggleColumnButton.Text = selected.Visible ? "Hide" : "Show";
        ColumnStatus.Text = "";
    }

    private void ChangeColumn(object? sender, EventArgs e)
    {
        if (sender is not Button button || button.CommandParameter is not string action || ColumnPicker.SelectedIndex < 0) return;
        var index = ColumnPicker.SelectedIndex;
        var selected = _layout[index];
        switch (action)
        {
            case "reset": _layout = DefaultLayout(); break;
            case "visibility":
                if (selected.Visible && _layout.Count(c => c.Visible) == 1)
                {
                    ColumnStatus.Text = "Keep at least one column visible.";
                    return;
                }
                _layout[index] = selected with { Visible = !selected.Visible };
                break;
            case "left" when index > 0: (_layout[index - 1], _layout[index]) = (_layout[index], _layout[index - 1]); break;
            case "right" when index < _layout.Count - 1: (_layout[index + 1], _layout[index]) = (_layout[index], _layout[index + 1]); break;
            case "width":
                double width = 0;
                if (!(selected.Key == "Path" && string.IsNullOrWhiteSpace(ColumnWidthEntry.Text)) &&
                    (!double.TryParse(ColumnWidthEntry.Text, out width) || !(width is >= 32 and <= 800)))
                {
                    ColumnStatus.Text = "Set 32–800 DIP. Leave Path blank for auto width.";
                    return;
                }
                _layout[index] = selected with { Width = width };
                break;
            default: return;
        }
        RefreshColumns(selected.Key);
    }

    private void RefreshColumns(string? selectedKey = null, bool persist = true)
    {
        if (_headingCells == null) return;
        _columnVersion++;
        if (persist) UiPreferences.Current.TrafficColumns = _layout.ToList();
        var selected = selectedKey == null ? 0 : _layout.FindIndex(c => c.Key == selectedKey);
        ColumnPicker.ItemsSource = _layout.Select(c => GetColumn(c.Key).Title).ToArray();
        ColumnPicker.SelectedIndex = selected;
        OnColumnPickerChanged(this, EventArgs.Empty);
        ApplyColumnDefinitions(ColumnHeader, _headingCells, header: true);
        UpdateContentWidth(Width);
        foreach (var row in _visibleRows) ApplyRealizedRow(row);
    }

    private static Column GetColumn(string key) => Array.Find(Columns, column => column.Key == key)!;

    private static Dictionary<string, View> InitialCells(Grid grid)
    {
        var cells = new Dictionary<string, View>(CoreColumns, StringComparer.Ordinal);
        for (int i = 0; i < CoreColumns; i++) cells.Add(Columns[i].Key, (View)grid.Children[i]);
        return cells;
    }

    private void ApplyRealizedRow(Grid row)
    {
        _visibleRows.Add(row);
        var layout = _cellLayouts.GetValue(row, static grid => new(InitialCells(grid)));
        if (layout.Version != _columnVersion)
        {
            layout.Version = _columnVersion;
            ApplyColumnDefinitions(row, layout.Cells, header: false);
        }
        if (_contentWidth > 0) row.WidthRequest = _contentWidth;
        row.TranslationX = -_horizontalOffset;
    }

    private void OnRequestRowUnloaded(object? sender, EventArgs e)
    {
        if (sender is Grid row) _visibleRows.Remove(row);
    }

    private void ApplyColumnDefinitions(Grid grid, Dictionary<string, View> cells, bool header)
    {
        grid.ColumnDefinitions.Clear();
        foreach (var spec in _layout)
        {
            if (!spec.Visible)
            {
                if (cells.TryGetValue(spec.Key, out var hidden)) hidden.IsVisible = false;
                continue;
            }
            if (!cells.TryGetValue(spec.Key, out var cell))
            {
                var column = GetColumn(spec.Key);
                cell = header ? MakeHeading(column) : MakeCell(column);
                grid.Children.Add(cell);
                cells.Add(spec.Key, cell);
            }
            Grid.SetColumn(cell, grid.ColumnDefinitions.Count);
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = spec.Width == 0 ? GridLength.Star : new GridLength(spec.Width) });
            cell.IsVisible = true;
        }
    }

    private Button MakeHeading(Column column)
    {
        var button = new Button { Text = column.Title, Command = Workspace?.SortTrafficCommand, CommandParameter = column.Key };
        button.SetDynamicResource(StyleProperty, "ColumnButton");
        return button;
    }

    private static Label MakeCell(Column column)
    {
        var label = new Label();
        label.SetDynamicResource(StyleProperty, "DesktopCell");
        label.SetBinding(Label.TextProperty, new Binding(column.Property, stringFormat: column.Key == "Time" ? "{0:HH:mm:ss.fff}" : null));
        label.SetBinding(ToolTipProperties.TextProperty, new Binding(column.Property));
        return label;
    }

    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        UpdateContentWidth(width);
    }

    private void UpdateContentWidth(double width)
    {
        if (ColumnHeader == null || width <= 0) return;
        double minimum = 0;
        foreach (var spec in _layout)
            if (spec.Visible) minimum += spec.Width == 0 ? MinimumFlexWidth : spec.Width;
        var content = Math.Max(minimum, width - 12);
        if (content == _contentWidth) return;
        _contentWidth = content;
        ColumnHeader.WidthRequest = content;
        foreach (var row in _visibleRows) row.WidthRequest = content;
    }

    // The header controls horizontal pan. The vertical CollectionView remains in a finite
    // Grid row; only realized rows receive the matching translation.
    private void OnColumnsScrolled(object? sender, ScrolledEventArgs e)
    {
        _horizontalOffset = e.ScrollX;
        foreach (var row in _visibleRows) row.TranslationX = -_horizontalOffset;
    }
}
