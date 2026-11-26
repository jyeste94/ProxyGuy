#if WINDOWS
using System.Globalization;
using Microsoft.Maui.Handlers;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using ProxyGuy.Helpers;
using Windows.System;
using Windows.UI.Core;
using Brushes = Microsoft.UI.Xaml.Media;
using Native = Microsoft.UI.Xaml;
using Input = Microsoft.UI.Xaml.Input;
using WinColor = Windows.UI.Color;

namespace ProxyGuy.Views.Controls;

using AutomationProperties = Microsoft.UI.Xaml.Automation.AutomationProperties;
using Controls = Microsoft.UI.Xaml.Controls;
using Point = Windows.Foundation.Point;
using Rect = Windows.Foundation.Rect;

internal sealed class CodeSurface(CodeViewer owner) : View
{
    internal CodeViewer Owner { get; } = owner;
}

internal sealed class CodeSurfaceHandler : ViewHandler<CodeSurface, NativeCodeSurface>
{
    public CodeSurfaceHandler() : base(ViewMapper) { }

    protected override NativeCodeSurface CreatePlatformView() => new(VirtualView.Owner);
    protected override void ConnectHandler(NativeCodeSurface platformView) => VirtualView.Owner.SurfaceReady();
}

// One native, selectable document, and a viewport-sized gutter that never enters its text or clipboard.
internal sealed class NativeCodeSurface : Controls.Grid
{
    private static readonly Native.Thickness EmptyThickness = new(0);
    private const PointOptions ClientPoint = PointOptions.Start | PointOptions.ClientCoordinates | PointOptions.AllowOffClient;
    private const int HighlightLimit = 128;
    private const int SyntaxBatchSize = 128;
    private const int GutterLimit = 320;
    private readonly CodeViewer _owner;
    private readonly ReadingBox _editor = new();
    private readonly Controls.Canvas _gutter = new();
    private readonly Controls.ColumnDefinition _gutterColumn = new();
    private readonly List<GutterMarker> _markers = [];
    private readonly List<(int Start, int End)> _matches = [];
    private readonly Brushes.RectangleGeometry _gutterClip = new();
    private readonly Brushes.SolidColorBrush _gutterText = new();
    private readonly Brushes.SolidColorBrush _gutterBackground = new();
    private readonly Brushes.SolidColorBrush _editorText = new();
    private readonly Brushes.SolidColorBrush _editorBackground = new();
    private readonly Windows.UI.ViewManagement.AccessibilitySettings _accessibility = new();
    private int _syntaxRevision;
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();
    private CodeProjection? _projection;
    private CodeDocument? _source;
    private IReadOnlySet<int>? _collapsed;
    private Controls.ScrollViewer? _scroll;
    private string? _query;
    private bool _queued;
    private bool _dark;
    private bool _highContrast;
    private bool _wrap = true;
    private double _fontSize;
    private WinColor _highlight;

    internal NativeCodeSurface(CodeViewer owner)
    {
        _owner = owner;
        _editor.IsReadOnly = true;
        _editor.IsSpellCheckEnabled = false;
        _editor.IsTextPredictionEnabled = false;
        _editor.FontFamily = new Brushes.FontFamily("Consolas");
        _editor.Padding = new Native.Thickness(5, 2, 2, 0);
        _editor.BorderThickness = EmptyThickness;
        _editor.CornerRadius = new Native.CornerRadius(0);
        _editor.FlowDirection = Native.FlowDirection.LeftToRight;
        _editor.Background = _editorBackground;
        _editor.Foreground = _editorText;
        AutomationProperties.SetAutomationId(_editor, owner.SurfaceAutomationId ?? "CodeViewerText");
        AutomationProperties.SetName(_editor, "Read-only traffic preview");
        _editor.SelectionChanged += (_, _) => _owner.SelectionChanged();
        _editor.PreviewKeyDown += EditorKeyDown;
        _editor.TemplateChanged += AttachViewport;
        var menu = new Controls.MenuFlyout();
        var copy = new Controls.MenuFlyoutItem { Text = "Copy" };
        var copyAll = new Controls.MenuFlyoutItem { Text = "Copy All" };
        copy.Click += async (_, _) => await _owner.CopyAsync(all: false);
        copyAll.Click += async (_, _) => await _owner.CopyAsync(all: true);
        menu.Opening += (_, _) =>
        {
            var selection = ReadSelection();
            copy.IsEnabled = selection.End > selection.Start;
            copyAll.IsEnabled = _owner.HasDocument;
        };
        menu.Items.Add(copy);
        menu.Items.Add(copyAll);
        _editor.ContextFlyout = menu;
        _editor.SelectionFlyout = menu;

        _gutter.Background = _gutterBackground;
        _gutter.Clip = _gutterClip;
        _gutter.SizeChanged += (_, e) =>
        {
            _gutterClip.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
            InvalidateGutter();
        };
        _editor.SizeChanged += (_, _) => InvalidateGutter();
        SizeChanged += (_, _) => InvalidateGutter();
        Loaded += (_, _) => AttachViewport();
        Unloaded += (_, _) => DetachViewport();
        ColumnDefinitions.Add(_gutterColumn);
        ColumnDefinitions.Add(new Controls.ColumnDefinition { Width = new Native.GridLength(1, Native.GridUnitType.Star) });
        Children.Add(_gutter);
        SetColumn(_editor, 1);
        Children.Add(_editor);
    }

    internal void Render(CodeProjection? projection, CodeDocument? source, IReadOnlySet<int> collapsed,
        double fontSize, bool wrap, bool dark, bool resetViewport)
    {
        _projection = projection;
        _source = source;
        _collapsed = collapsed;
        _matches.Clear();
        _query = null;
        Configure(fontSize, wrap, dark);
        var document = _editor.Document;
        document.UndoLimit = 0;
        document.BatchDisplayUpdates();
        // RichEdit also blocks programmatic SetText when read-only. Never yield while it is writable.
        _editor.IsReadOnly = false;
        try
        {
            var format = document.GetDefaultCharacterFormat();
            format.Name = "Consolas";
            format.Size = (float)(fontSize * 0.75);
            format.ForegroundColor = _editorText.Color;
            format.BackgroundColor = _editorBackground.Color;
            document.SetDefaultCharacterFormat(format);
            // This is never passed as RTF or markup; do not create active links or hidden ranges.
            document.SetText(TextSetOptions.Unlink | TextSetOptions.Unhide, projection?.Text ?? "");
            PaintSyntax(source?.Tokens);
            document.Selection.SetRange(0, 0);
        }
        finally
        {
            _editor.IsReadOnly = true;
            document.ApplyDisplayUpdates();
        }
        if (resetViewport) _scroll?.ChangeView(0, 0, null, true);
        InvalidateGutter();
    }

    internal void UpdateOptions(double fontSize, bool wrap, bool dark)
    {
        var reformat = fontSize != _fontSize || dark != _dark || _accessibility.HighContrast != _highContrast;
        var oldQuery = _query;
        Configure(fontSize, wrap, dark);
        if (reformat && _projection is { Text.Length: > 0 } projection)
        {
            var document = _editor.Document;
            document.BatchDisplayUpdates();
            _editor.IsReadOnly = false;
            try
            {
                var range = document.GetRange(0, projection.Text.Length);
                var format = range.CharacterFormat;
                format.Size = (float)(fontSize * 0.75);
                format.ForegroundColor = _editorText.Color;
                format.BackgroundColor = _editorBackground.Color;
                range.CharacterFormat = format;
                PaintSyntax(_source?.Tokens);
                _matches.Clear();
                _query = null;
            }
            finally
            {
                _editor.IsReadOnly = true;
                document.ApplyDisplayUpdates();
            }
            Highlight(oldQuery);
        }
        InvalidateGutter();
    }

    private void Configure(double fontSize, bool wrap, bool dark)
    {
        _fontSize = fontSize;
        _dark = dark;
        _highContrast = _accessibility.HighContrast;
        _editor.RequestedTheme = dark ? Native.ElementTheme.Dark : Native.ElementTheme.Light;
        _editor.FontSize = fontSize;
        _editorText.Color = _highContrast ? _uiSettings.UIElementColor(Windows.UI.ViewManagement.UIElementType.WindowText) :
            dark ? Color(226, 232, 240) : Color(30, 41, 59);
        _editorBackground.Color = _highContrast ? _uiSettings.UIElementColor(Windows.UI.ViewManagement.UIElementType.Window) :
            dark ? Color(24, 32, 47) : Color(248, 250, 252);
        _gutterText.Color = _highContrast ? _editorText.Color : dark ? Color(157, 171, 190) : Color(81, 97, 119);
        _gutterBackground.Color = _highContrast ? _editorBackground.Color : dark ? Color(30, 41, 59) : Color(232, 238, 245);
        _highlight = dark ? Color(113, 86, 22) : Color(255, 227, 128);
        if (_wrap != wrap)
        {
            _wrap = wrap;
            _editor.TextWrapping = wrap ? Native.TextWrapping.Wrap : Native.TextWrapping.NoWrap;
            Controls.ScrollViewer.SetHorizontalScrollMode(_editor, wrap ? Controls.ScrollMode.Disabled : Controls.ScrollMode.Enabled);
            Controls.ScrollViewer.SetHorizontalScrollBarVisibility(_editor, wrap ? Controls.ScrollBarVisibility.Disabled : Controls.ScrollBarVisibility.Auto);
        }
        var lastLine = _projection is { Lines.Length: > 0 } projection ? projection.Lines[^1].Number : 1;
        var digits = lastLine.ToString(CultureInfo.InvariantCulture).Length;
        _gutterColumn.Width = new Native.GridLength(27 + fontSize * Math.Max(2, digits) * 0.64);
    }

    private void PaintSyntax(IReadOnlyList<CodeToken>? tokens)
    {
        var revision = ++_syntaxRevision;
        if (_highContrast || _projection is not { } projection || tokens is not { Count: > 0 }) return;
        var first = Math.Min(tokens.Count, SyntaxBatchSize);
        PaintSyntaxRange(projection, tokens, 0, first);
        if (first < tokens.Count) QueueSyntax(projection, tokens, first, revision);
    }

    private void QueueSyntax(CodeProjection projection, IReadOnlyList<CodeToken> tokens, int start, int revision)
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (revision != _syntaxRevision || !ReferenceEquals(projection, _projection)) return;
            var next = Math.Min(tokens.Count, start + SyntaxBatchSize);
            var document = _editor.Document;
            document.BatchDisplayUpdates();
            _editor.IsReadOnly = false;
            try { PaintSyntaxRange(projection, tokens, start, next); }
            finally
            {
                _editor.IsReadOnly = true;
                document.ApplyDisplayUpdates();
            }
            if (next < tokens.Count) QueueSyntax(projection, tokens, next, revision);
        });
    }

    private void PaintSyntaxRange(CodeProjection projection, IReadOnlyList<CodeToken> tokens, int from, int to)
    {
        var range = _editor.Document.GetRange(0, 0);
        for (int i = from; i < to; i++)
        {
            var token = tokens[i];
            var start = projection.ToDisplay(token.Start);
            var end = projection.ToDisplay(token.Start + token.Length);
            if (end <= start) continue;
            range.SetRange(start, end);
            var format = range.CharacterFormat;
            format.ForegroundColor = Tone(token.Tone);
            range.CharacterFormat = format;
        }
    }

    internal void Highlight(string? query)
    {
        if (_projection is not { } projection || _source is not { } source || query == _query) return;
        _query = query;
        var document = _editor.Document;
        if (_matches.Count == 0 && (string.IsNullOrEmpty(query) || _highContrast)) return;
        document.BatchDisplayUpdates();
        _editor.IsReadOnly = false;
        try
        {
            var range = document.GetRange(0, 0);
            foreach (var match in _matches) Paint(match.Start, match.End, _editorBackground.Color);
            _matches.Clear();
            if (string.IsNullOrEmpty(query) || _highContrast) return;
            var text = projection.Text.AsSpan();
            for (var i = 0; i < text.Length && _matches.Count < HighlightLimit;)
            {
                var next = text[i..].IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (next < 0) break;
                var start = i + next;
                var end = start + query.Length;
                i = start + 1;
                var sourceStart = projection.ToSource(start);
                var sourceEnd = projection.ToSource(end, end: true);
                if (!source.Source.AsSpan(sourceStart, sourceEnd - sourceStart).Equals(query, StringComparison.OrdinalIgnoreCase)) continue;
                Paint(start, end, _highlight);
                _matches.Add((start, end));
            }

            void Paint(int start, int end, WinColor color)
            {
                range.SetRange(start, end);
                var format = range.CharacterFormat;
                format.BackgroundColor = color;
                range.CharacterFormat = format;
            }
        }
        finally
        {
            _editor.IsReadOnly = true;
            document.ApplyDisplayUpdates();
        }
    }

    internal (int Start, int End) ReadSelection()
    {
        var selection = _editor.Document.Selection;
        return (selection.StartPosition, selection.EndPosition);
    }

    internal void Select(int start, int end, bool reveal)
    {
        if (reveal) _editor.Focus(Native.FocusState.Programmatic);
        _editor.Document.Selection.SetRange(start, end);
        if (reveal) _editor.Document.GetRange(start, end).ScrollIntoView(PointOptions.Start);
    }

    internal int TopPosition() => _scroll is null ? 0 :
        _editor.Document.GetRangeFromPoint(new Point(2, 2), PointOptions.ClientCoordinates).StartPosition;

    internal void Reveal(int position) => _editor.Document.GetRange(position, position)
        .ScrollIntoView(PointOptions.Start | PointOptions.NoHorizontalScroll);

    private void EditorKeyDown(object sender, Input.KeyRoutedEventArgs e)
    {
        var control = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0;
        var shift = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) != 0;
        if (control && e.Key == VirtualKey.F)
        {
            e.Handled = true;
            _owner.FocusFind();
        }
        else if (e.Key == VirtualKey.F3)
        {
            e.Handled = true;
            _owner.Find(forward: !shift);
        }
        else if (control && e.Key is VirtualKey.C or VirtualKey.Insert)
        {
            e.Handled = true;
            _ = _owner.CopyAsync(all: false);
        }
    }

    private void AttachViewport()
    {
        var scroll = _editor.Viewport;
        if (!ReferenceEquals(_scroll, scroll))
        {
            DetachViewport();
            _scroll = scroll;
            if (_scroll is not null) _scroll.ViewChanged += ViewportChanged;
        }
        InvalidateGutter();
    }

    private void DetachViewport()
    {
        if (_scroll is not null) _scroll.ViewChanged -= ViewportChanged;
        _scroll = null;
    }

    private void ViewportChanged(object? sender, Controls.ScrollViewerViewChangedEventArgs e) => InvalidateGutter();

    private void InvalidateGutter()
    {
        if (_queued) return;
        _queued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _queued = false;
            UpdateGutter();
        });
    }

    private void UpdateGutter()
    {
        var visible = 0;
        if (_projection is { Lines.Length: > 0 } projection && _gutter.ActualHeight > 0 && _scroll is not null)
        {
            var first = Math.Max(0, projection.LineAt(TopPosition()) - 1);
            var height = Math.Min(_gutter.ActualHeight, _scroll.ActualHeight);
            var range = _editor.Document.GetRange(0, 0);
            for (var index = first; index < projection.Lines.Length && visible < GutterLimit; index++)
            {
                var line = projection.Lines[index];
                range.SetRange(line.DisplayStart, line.DisplayStart);
                range.GetPoint(HorizontalCharacterAlignment.Left, VerticalCharacterAlignment.Top, ClientPoint, out var point);
                if (point.Y >= height) break;
                if (point.Y < -_fontSize * 1.5) continue;
                if (visible == _markers.Count)
                {
                    var marker = new GutterMarker(_owner, _gutterText);
                    _markers.Add(marker);
                    _gutter.Children.Add(marker);
                }
                var row = _markers[visible++];
                row.Update(line, _collapsed?.Contains(line.FoldIndex) == true, _fontSize, _gutter.ActualWidth);
                Controls.Canvas.SetTop(row, point.Y);
            }
        }
        for (var i = visible; i < _markers.Count; i++) _markers[i].Visibility = Native.Visibility.Collapsed;
    }

    private WinColor Tone(CodeTone tone) => (_dark, tone) switch
    {
        (true, CodeTone.Key or CodeTone.Attribute) => Color(147, 197, 253),
        (true, CodeTone.String) => Color(134, 239, 172),
        (true, CodeTone.Number) => Color(254, 202, 129),
        (true, CodeTone.Keyword) => Color(216, 180, 254),
        (true, CodeTone.Comment) => Color(160, 174, 192),
        (true, CodeTone.Tag) => Color(165, 180, 252),
        (true, _) => Color(196, 208, 227),
        (false, CodeTone.Key or CodeTone.Attribute) => Color(30, 64, 175),
        (false, CodeTone.String) => Color(21, 100, 55),
        (false, CodeTone.Number) => Color(146, 58, 13),
        (false, CodeTone.Keyword) => Color(107, 33, 168),
        (false, CodeTone.Comment) => Color(75, 91, 113),
        (false, CodeTone.Tag) => Color(67, 56, 165),
        _ => Color(51, 65, 85)
    };

    private static WinColor Color(byte red, byte green, byte blue) => new() { A = 255, R = red, G = green, B = blue };

    private sealed class ReadingBox : Controls.RichEditBox
    {
        internal Controls.ScrollViewer? Viewport { get; private set; }
        internal event Action? TemplateChanged;

        protected override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            Viewport = GetTemplateChild("ContentElement") as Controls.ScrollViewer;
            TemplateChanged?.Invoke();
        }
    }

    private sealed class GutterMarker : Controls.Grid
    {
        private readonly Controls.TextBlock _number;
        private readonly Controls.Button _fold;
        private int _foldIndex = -1;
        private int _line;
        private bool _folded;

        internal GutterMarker(CodeViewer owner, Brushes.Brush foreground)
        {
            ColumnDefinitions.Add(new Controls.ColumnDefinition { Width = new Native.GridLength(1, Native.GridUnitType.Star) });
            ColumnDefinitions.Add(new Controls.ColumnDefinition { Width = new Native.GridLength(22) });
            _number = new Controls.TextBlock
            {
                Foreground = foreground,
                FontFamily = new Brushes.FontFamily("Consolas"),
                TextAlignment = Native.TextAlignment.Right,
                IsHitTestVisible = false
            };
            _fold = new Controls.Button
            {
                Foreground = foreground,
                Background = new Brushes.SolidColorBrush(default(WinColor)),
                Padding = EmptyThickness,
                BorderThickness = EmptyThickness,
                MinHeight = 0,
                MinWidth = 0,
                Width = 21,
                HorizontalAlignment = Native.HorizontalAlignment.Center,
                VerticalAlignment = Native.VerticalAlignment.Center
            };
            _fold.Click += (_, _) => owner.ToggleFold(_foldIndex);
            Children.Add(_number);
            SetColumn(_fold, 1);
            Children.Add(_fold);
        }

        internal void Update(CodeLine line, bool folded, double fontSize, double width)
        {
            Width = width;
            Height = fontSize * 1.3;
            _fold.Height = Height;
            _number.FontSize = fontSize;
            _fold.FontSize = fontSize;
            _fold.Visibility = line.FoldIndex < 0 ? Native.Visibility.Collapsed : Native.Visibility.Visible;
            if (_line != line.Number || _foldIndex != line.FoldIndex || _folded != folded)
            {
                _line = line.Number;
                _foldIndex = line.FoldIndex;
                _folded = folded;
                _number.Text = line.Number.ToString(CultureInfo.InvariantCulture);
                if (line.FoldIndex >= 0)
                {
                    _fold.Content = folded ? "▸" : "▾";
                    AutomationProperties.SetName(_fold, $"{(folded ? "Expand" : "Collapse")} line {line.Number}");
                }
            }
            Visibility = Native.Visibility.Visible;
        }
    }
}
#endif
