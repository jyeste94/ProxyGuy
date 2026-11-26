#if WINDOWS
using NativeTextBox = Microsoft.UI.Xaml.Controls.TextBox;
using NativeScrollViewer = Microsoft.UI.Xaml.Controls.ScrollViewer;
using NativeScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility;
using NativeScrollMode = Microsoft.UI.Xaml.Controls.ScrollMode;
#endif

using Microsoft.Maui.ApplicationModel.DataTransfer;
using ProxyGuy.Helpers;
using ProxyGuy.ViewModels;

namespace ProxyGuy.Views.Controls;

public partial class DetailsPanel : ContentView
{
    private int _match = -1;
#if WINDOWS
    private bool _wrap = true;
#endif

    public DetailsPanel()
    {
        InitializeComponent();
    }

    private async void ChangeJsonRow(object? sender, EventArgs args)
    {
        if (sender is not Button { BindingContext: JsonTreeRow row } ||
            BindingContext is not RequestInspectorViewModel inspector) return;
        var collapsed = await inspector.ChangeJsonRowAsync(row);
        if (collapsed is not null)
            JsonTreeView.ScrollTo(collapsed, position: ScrollToPosition.MakeVisible, animate: false);
    }

    private void SearchChanged(object? sender, TextChangedEventArgs args) => ResetSearch();

    private void ViewerTextChanged(object? sender, TextChangedEventArgs args)
    {
        CopyButton.IsEnabled = !string.IsNullOrEmpty(args.NewTextValue);
        ResetSearch();
    }

    private void ResetSearch()
    {
        _match = -1;
        if (ViewerFeedback is not null) ViewerFeedback.Text = "";
    }

    private void FindNext(object? sender, EventArgs args) => Find(forward: true);
    private void FindPrevious(object? sender, EventArgs args) => Find(forward: false);

    private void Find(bool forward)
    {
        var query = FindEntry.Text;
        if (string.IsNullOrEmpty(query))
        {
            FindEntry.Focus();
            return;
        }

        var text = CodeEditor.Text.AsSpan();
#if WINDOWS
        // Native selection offsets must be taken from native text, including its line endings.
        var textBox = CodeEditor.Handler?.PlatformView as NativeTextBox;
        if (textBox is not null) text = textBox.Text.AsSpan();
#endif
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (forward)
        {
            var start = _match < 0 ? 0 : Math.Min(_match + query.Length, text.Length);
            var next = text[start..].IndexOf(query.AsSpan(), comparison);
            _match = next < 0 && start > 0 ? text.IndexOf(query.AsSpan(), comparison) : next < 0 ? -1 : start + next;
        }
        else
        {
            var end = _match < 0 ? text.Length : Math.Min(_match, text.Length);
            _match = text[..end].LastIndexOf(query.AsSpan(), comparison);
            if (_match < 0 && end < text.Length) _match = text.LastIndexOf(query.AsSpan(), comparison);
        }

        ViewerFeedback.Text = _match < 0 ? "No matches" : $"Match at character {_match + 1:N0}";
        if (_match < 0) return;
        CodeEditor.Focus();
#if WINDOWS
        if (textBox is not null)
        {
            textBox.Select(_match, query.Length);
            return;
        }
#endif
        CodeEditor.CursorPosition = _match;
        CodeEditor.SelectionLength = query.Length;
    }

    private async void CopyViewerText(object? sender, EventArgs args)
    {
        var text = CodeEditor.Text;
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            await Clipboard.Default.SetTextAsync(text);
            ViewerFeedback.Text = "Copied";
        }
        catch (Exception)
        {
            ViewerFeedback.Text = "Clipboard unavailable";
        }
    }

    private void ViewerHandlerChanged(object? sender, EventArgs args)
    {
#if WINDOWS
        ApplyWrap();
#endif
    }

    private void ToggleWrap(object? sender, EventArgs args)
    {
#if WINDOWS
        _wrap = !_wrap;
        ApplyWrap();
#endif
    }

#if WINDOWS
    private void ApplyWrap()
    {
        if (CodeEditor?.Handler?.PlatformView is not NativeTextBox textBox) return;
        WrapButton.IsVisible = true;
        WrapButton.Text = _wrap ? "Wrap: on" : "Wrap: off";
        textBox.TextWrapping = _wrap ? Microsoft.UI.Xaml.TextWrapping.Wrap : Microsoft.UI.Xaml.TextWrapping.NoWrap;
        NativeScrollViewer.SetHorizontalScrollMode(textBox, _wrap ? NativeScrollMode.Disabled : NativeScrollMode.Enabled);
        NativeScrollViewer.SetHorizontalScrollBarVisibility(textBox, _wrap ? NativeScrollBarVisibility.Disabled : NativeScrollBarVisibility.Auto);
    }
#endif
}