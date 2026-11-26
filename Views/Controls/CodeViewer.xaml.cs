using Microsoft.Maui.ApplicationModel.DataTransfer;
using ProxyGuy.Helpers;

namespace ProxyGuy.Views.Controls;

public partial class CodeViewer : ContentView
{
    public static readonly BindableProperty TextProperty = BindableProperty.Create(
        nameof(Text), typeof(string), typeof(CodeViewer), "", propertyChanged: InputChanged);
    public static readonly BindableProperty ContentTypeProperty = BindableProperty.Create(
        nameof(ContentType), typeof(string), typeof(CodeViewer), propertyChanged: InputChanged);
    public static readonly BindableProperty AnalysisCharacterLimitProperty = BindableProperty.Create(
        nameof(AnalysisCharacterLimit), typeof(int), typeof(CodeViewer), CodeDocument.PageCharacters,
        validateValue: static (_, value) => value is int limit && limit is >= 0 and <= CodeDocument.PageCharacters,
        propertyChanged: InputChanged);

    public string? Text { get => (string?)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string? ContentType { get => (string?)GetValue(ContentTypeProperty); set => SetValue(ContentTypeProperty, value); }
    public int AnalysisCharacterLimit { get => (int)GetValue(AnalysisCharacterLimitProperty); set => SetValue(AnalysisCharacterLimitProperty, value); }
    public string? SurfaceAutomationId { get; set; }

    private CancellationTokenSource? _preparation;
    private CodeDocument? _document;
    private CodeProjection? _projection;
    private readonly HashSet<int> _collapsed = [];
    private Application? _themeSource;
    private int _page;
    private int _match = -1;
    private int _queryRevision;
    private bool _finding;
    private bool _loaded;
    private bool _wrap = true;
    private bool _highlight = true;
    private int _zoom = 100;
    private double FontSizeInDip => 13 * _zoom / 100d;

#if WINDOWS
    private CodeSurface? _surface;
    private NativeCodeSurface? Native => _surface?.Handler?.PlatformView as NativeCodeSurface;
#else
    private Editor? _surface;
#endif

    public CodeViewer()
    {
        InitializeComponent();
        FindEntry.MaxLength = CodeDocument.FindLimit;
#if !WINDOWS
        WrapButton.IsVisible = false; // MAUI's portable Editor always wraps.
        HighlightButton.IsVisible = false;
#endif
        Loaded += ViewerLoaded;
        Unloaded += ViewerUnloaded;
    }

    protected override void OnPropertyChanged(string? propertyName = null)
    {
        base.OnPropertyChanged(propertyName);
        if (propertyName == nameof(IsVisible) && _loaded)
        {
            if (IsVisible && _document is null) Prepare();
            else if (!IsVisible) CancelPreparation();
        }
    }

    private static void InputChanged(BindableObject sender, object oldValue, object newValue) => ((CodeViewer)sender).Prepare();

    private void ViewerLoaded(object? sender, EventArgs e)
    {
        _loaded = true;
        _themeSource = Application.Current;
        if (_themeSource is not null) _themeSource.RequestedThemeChanged += ThemeChanged;
        if (_document is null) Prepare();
        else ApplyOptions();
    }

    private void ViewerUnloaded(object? sender, EventArgs e)
    {
        _loaded = false;
        if (_themeSource is not null) _themeSource.RequestedThemeChanged -= ThemeChanged;
        _themeSource = null;
        CancelPreparation();
    }

    private void ThemeChanged(object? sender, AppThemeChangedEventArgs e) => ApplyOptions();

    private void CancelPreparation()
    {
        var previous = _preparation;
        _preparation = null;
        previous?.Cancel();
    }

    private async void Prepare()
    {
        CancelPreparation();
        if (_document is not null)
        {
            _document = null;
            _projection = null;
            _collapsed.Clear();
            _page = 0;
            _match = -1;
            Feedback.Text = "";
            ApplyProjection(resetViewport: false);
            UpdateTools();
        }
        var source = Text;
        if (!_loaded || !IsVisible || string.IsNullOrEmpty(source)) return;
        using var request = new CancellationTokenSource();
        _preparation = request;
        var token = request.Token;
        var mime = ContentType;
        var limit = AnalysisCharacterLimit;
        try
        {
            // Coalesce changing selection, MIME and text bindings; fast scrolling never starts a lexer per row.
            await Task.Delay(35, token);
            var document = await Task.Run(() => CodeDocument.Create(source, mime, limit, token), token);
            if (!ReferenceEquals(request, _preparation)) return;
            _document = document;
            ShowPage(0);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(request, _preparation)) _preparation = null;
        }
    }

    private void EnsureSurface()
    {
        if (_surface is not null) return;
#if WINDOWS
        _surface = new CodeSurface(this);
#else
        _surface = new Editor
        {
            AutomationId = SurfaceAutomationId,
            IsReadOnly = true,
            IsSpellCheckEnabled = false,
            IsTextPredictionEnabled = false,
            Style = (Style?)Application.Current?.Resources["CodeEditorStyle"]
        };
        SemanticProperties.SetDescription(_surface, "Read-only traffic preview");
        _surface.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Editor.SelectionLength)) SelectionChanged();
        };
#endif
        SurfaceHost.Add(_surface);
    }

    internal void SurfaceReady() => ApplyProjection(resetViewport: false);

    private void ApplyProjection(bool resetViewport)
    {
#if WINDOWS
        if (Native is not { } native) return;
        native.Render(_projection, _document, _collapsed, FontSizeInDip, _wrap,
            Application.Current?.RequestedTheme == AppTheme.Dark, resetViewport);
        PaintMatches();
#else
        if (_surface is not { } editor) return;
        editor.Text = _projection?.Text.Replace('\r', '\n') ?? "";
        editor.FontSize = FontSizeInDip;
#endif
    }

    private void ShowPage(int page, int revealThrough = 0, bool resetViewport = true)
    {
        if (_document is not { } document) return;
        _page = page;
        _projection = document.Project(page, _collapsed, revealThrough);
        var createSurface = _surface is null;
        EnsureSurface();
        // An attached Windows handler calls SurfaceReady as it is created.
#if WINDOWS
        if (!createSurface) ApplyProjection(resetViewport);
#else
        ApplyProjection(resetViewport);
#endif
        UpdateTools();
    }

    private void UpdateTools()
    {
        var foldCount = _document?.Folds.Count ?? 0;
        var pageCount = _document?.Pages.Length ?? 0;
        var language = _document?.Language ?? CodeLanguage.Plain;
        SyntaxLabel.Text = language switch
        {
            CodeLanguage.Json => "JSON",
            CodeLanguage.Xml => "XML",
            CodeLanguage.Html => "HTML",
            CodeLanguage.JavaScript => "JavaScript",
            CodeLanguage.Css => "CSS",
            CodeLanguage.Http => "HTTP",
            _ => "Plain text"
        };
        FoldTools.IsVisible = foldCount > 0;
        ExpandButton.IsEnabled = _collapsed.Count > 0;
        CollapseButton.IsEnabled = _collapsed.Count < foldCount;
        PageTools.IsVisible = pageCount > 1;
        PageLabel.Text = pageCount > 1 ? $"Page {_page + 1:N0} / {pageCount:N0}" : "";
        NextPageButton.IsEnabled = _page + 1 < pageCount;
        PreviousPageButton.IsEnabled = _page > 0;
        LimitNotice.IsVisible = _document?.AnalysisLimited == true;
        LimitNotice.Text = foldCount > 0 || _document?.Tokens.Count > 0
            ? "Syntax analysis reached its limit" : "Syntax analysis skipped at the viewer’s size limit";
        CopyAllButton.IsEnabled = _document is not null;
        SelectionChanged();
        UpdateSearchButtons();
    }

    private void PreviousPage(object? sender, EventArgs e) => MovePage(-1);
    private void NextPage(object? sender, EventArgs e) => MovePage(1);

    private void MovePage(int delta)
    {
        var target = _page + delta;
        if (_document is null || (uint)target >= (uint)_document.Pages.Length) return;
        _match = -1;
        Feedback.Text = "";
        ShowPage(target);
    }

    private void ToggleWrap(object? sender, EventArgs e)
    {
        _wrap = !_wrap;
        WrapButton.Text = _wrap ? "Wrap: on" : "Wrap: off";
        ApplyOptions();
    }

    private void ZoomIn(object? sender, EventArgs e) => SetZoom(_zoom + 10);
    private void ZoomOut(object? sender, EventArgs e) => SetZoom(_zoom - 10);
    private void ResetZoom(object? sender, EventArgs e) => SetZoom(100);

    internal void SetZoom(int zoom)
    {
        _zoom = Math.Clamp(zoom, 70, 220);
        ZoomOutButton.IsEnabled = _zoom > 70;
        ZoomInButton.IsEnabled = _zoom < 220;
        ZoomResetButton.Text = $"{_zoom}%";
        ApplyOptions();
    }

    private void ApplyOptions()
    {
#if WINDOWS
        Native?.UpdateOptions(FontSizeInDip, _wrap, Application.Current?.RequestedTheme == AppTheme.Dark);
#else
        if (_surface is { } editor) editor.FontSize = FontSizeInDip;
#endif
    }

    internal void SelectionChanged()
    {
        var (start, end) = ReadSelection();
        CopyButton.IsEnabled = _projection is not null && end > start;
    }

    private (int Start, int End) ReadSelection()
    {
#if WINDOWS
        return Native?.ReadSelection() ?? default;
#else
        return _surface is { } editor ? (editor.CursorPosition, editor.CursorPosition + editor.SelectionLength) : default;
#endif
    }

    private void Select(int start, int end, bool reveal)
    {
#if WINDOWS
        Native?.Select(start, end, reveal);
#else
        if (_surface is not { } editor) return;
        if (reveal) editor.Focus();
        editor.CursorPosition = start;
        editor.SelectionLength = end - start;
#endif
        SelectionChanged();
    }

    private (int Start, int End, int Top) ReadingPosition()
    {
        if (_projection is not { } projection) return default;
        var (start, end) = ReadSelection();
#if WINDOWS
        var top = Native?.TopPosition() ?? start;
#else
        var top = start;
#endif
        return (projection.ToSource(start), projection.ToSource(end, end > start), projection.ToSource(top));
    }

    private void RestoreReadingPosition((int Start, int End, int Top) position)
    {
        if (_projection is not { } projection) return;
        Select(projection.ToDisplay(position.Start), projection.ToDisplay(position.End), reveal: false);
#if WINDOWS
        Native?.Reveal(projection.ToDisplay(position.Top));
#endif
    }

    private void ExpandAll(object? sender, EventArgs e) => ChangeAllFolds(collapse: false);
    private void CollapseAll(object? sender, EventArgs e) => ChangeAllFolds(collapse: true);

    private void ChangeAllFolds(bool collapse)
    {
        if (_document is not { } document) return;
        var position = ReadingPosition();
        _collapsed.Clear();
        if (collapse)
            for (var i = 0; i < document.Folds.Count; i++) _collapsed.Add(i);
        ShowPage(_page, resetViewport: false);
        RestoreReadingPosition(position);
    }

    private void ToggleCaretFold(object? sender, EventArgs e)
    {
        if (_document is not { } document || _projection is not { Lines.Length: > 0 } projection) return;
        var caret = ReadSelection().Start;
        var source = projection.ToSource(caret);
        var chosen = -1;
        for (var i = 0; i < document.Folds.Count; i++)
        {
            var fold = document.Folds[i];
            if (fold.OpenStart > source) break;
            if (source <= fold.InteriorEnd) chosen = i;
        }
        if (chosen < 0) chosen = projection.Lines[projection.LineAt(caret)].FoldIndex;
        if (chosen >= 0) ToggleFold(chosen);
        else Feedback.Text = "Place the caret inside a foldable region";
    }

    internal void ToggleFold(int fold)
    {
        if (_document is null || (uint)fold >= (uint)_document.Folds.Count) return;
        var position = ReadingPosition();
        if (!_collapsed.Remove(fold)) _collapsed.Add(fold);
        ShowPage(_page, resetViewport: false);
        RestoreReadingPosition(position);
    }

    private void QueryChanged(object? sender, TextChangedEventArgs e)
    {
        _match = -1;
        Feedback.Text = "";
        UpdateSearchButtons();
        var revision = ++_queryRevision;
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(90), () =>
        {
            if (_loaded && revision == _queryRevision) PaintMatches();
        });
    }

    private void UpdateSearchButtons() => NextMatchButton.IsEnabled = PreviousMatchButton.IsEnabled =
        _document is not null && !_finding && !string.IsNullOrEmpty(FindEntry.Text);

    internal void FocusFind()
    {
        FindBar.IsVisible = true;
        FindEntry.Focus();
    }

    private void ToggleFind(object? sender, EventArgs e)
    {
        if (FindBar.IsVisible) FindBar.IsVisible = false;
        else FocusFind();
    }
    internal void FindNext(object? sender, EventArgs e) => Find(forward: true);
    private void FindPrevious(object? sender, EventArgs e) => Find(forward: false);

    internal async void Find(bool forward)
    {
        if (FindEntry.Text is not { Length: > 0 } query) { FocusFind(); return; }
        if (_finding || _document is not { } document) return;
        var revision = _queryRevision;
        var current = _match;
        int result;
        if (document.Pages.Length > 1)
        {
            _finding = true;
            UpdateSearchButtons();
            try { result = await Task.Run(() => document.Find(query, current, forward)); }
            finally { _finding = false; UpdateSearchButtons(); }
        }
        else result = document.Find(query, current, forward);
        if (!ReferenceEquals(document, _document) || revision != _queryRevision || !_loaded) return;
        _match = result;
        Feedback.Text = result < 0 ? "No matches" : $"Match at character {result + 1:N0}";
        if (result < 0) return;
        var end = result + query.Length;
        var expanded = false;
        for (var i = 0; i < document.Folds.Count; i++)
        {
            var fold = document.Folds[i];
            if (fold.OpenStart > end) break;
            if (result < fold.InteriorEnd && end > fold.InteriorStart) expanded |= _collapsed.Remove(i);
        }
        var page = document.PageAt(result);
        if (page != _page || expanded || (_projection?.Page.End ?? 0) < end)
            ShowPage(page, end, resetViewport: page != _page);
        PaintMatches();
        if (_projection is { } projection) Select(projection.ToDisplay(result), projection.ToDisplay(end), reveal: true);
    }

    private void ToggleHighlight(object? sender, EventArgs e)
    {
        _highlight = !_highlight;
        HighlightButton.Text = _highlight ? "Highlight: on" : "Highlight: off";
        PaintMatches();
    }

    private void PaintMatches()
    {
#if WINDOWS
        Native?.Highlight(_highlight ? FindEntry.Text : null);
#endif
    }

    private async void CopyClicked(object? sender, EventArgs e) => await CopyAsync(all: false);
    private async void CopyAllClicked(object? sender, EventArgs e) => await CopyAsync(all: true);

    internal async Task CopyAsync(bool all)
    {
        if (_document is not { } document) return;
        var text = document.Source;
        if (!all)
        {
            if (_projection is not { } projection) return;
            var (start, end) = ReadSelection();
            if (start >= end) return;
            var sourceStart = projection.ToSource(start);
            var sourceEnd = projection.ToSource(end, end: true);
            if (sourceStart >= sourceEnd) return;
            text = text[sourceStart..sourceEnd];
        }
        try
        {
            await Clipboard.Default.SetTextAsync(text);
            if (ReferenceEquals(document, _document)) Feedback.Text = "Copied";
        }
        catch (Exception)
        {
            if (ReferenceEquals(document, _document)) Feedback.Text = "Clipboard unavailable";
        }
    }

    internal bool HasDocument => _document is not null;
}
