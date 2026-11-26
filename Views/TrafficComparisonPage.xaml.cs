using System.Globalization;
using System.Text;
using ProxyGuy.Helpers;
using ProxyGuy.Models;
using static ProxyGuy.Helpers.TrafficComparison;

namespace ProxyGuy.Views;

public partial class TrafficComparisonPage : ContentPage
{
    private enum Section { Status, Headers, Body }
    // Allow both full-sized bodies and their diff markers in the unified editor.
    private const int PreviewLimit = 2 * MaxTextLength + 64 * 1024;
    private readonly RequestInfo _left;
    private readonly RequestInfo _right;
    private CancellationTokenSource? _work;
    private Comparison? _comparison;
    private string _ignoredPaths = "";
    private bool _visible;
    private bool _closing;

    internal TrafficComparisonPage(RequestInfo left, RequestInfo right)
    {
        InitializeComponent();
        _left = left;
        _right = right;
        LeftTitle.Text = $"Left · #{left.Sequence} · {left.Method} {left.Url}";
        RightTitle.Text = $"Right · #{right.Sequence} · {right.Method} {right.Url}";
        ToolTipProperties.SetText(LeftTitle, LeftTitle.Text);
        ToolTipProperties.SetText(RightTitle, RightTitle.Text);
        IgnoredPathsEditor.MaxLength = MaxIgnoreLength;
        DirectionPicker.SelectedIndex = 1;
        SectionPicker.SelectedIndex = (int)Section.Status;
        LayoutPicker.SelectedIndex = 0;
        DirectionPicker.SelectedIndexChanged += async (_, _) => await RefreshAsync();
        SectionPicker.SelectedIndexChanged += async (_, _) => await RefreshAsync();
        LayoutPicker.SelectedIndexChanged += async (_, _) => await RefreshAsync(reuseComparison: true);
        JsonSwitch.Toggled += async (_, _) => await ApplyJsonOptionsAsync();
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _visible = true;
        _ = RefreshAsync(reuseComparison: true);
    }

    protected override void OnDisappearing()
    {
        _visible = false;
        _work?.Cancel();
        base.OnDisappearing();
    }

    private async void OnCloseClicked(object? sender, EventArgs e)
    {
        if (_closing) return;
        _closing = true;
        try { await Navigation.PopModalAsync(); }
        finally { _closing = false; }
    }

    private async void OnApplyClicked(object? sender, EventArgs e) => await ApplyJsonOptionsAsync();

    private Task ApplyJsonOptionsAsync()
    {
        _ignoredPaths = IgnoredPathsEditor.Text ?? "";
        return RefreshAsync();
    }

    private async Task RefreshAsync(bool reuseComparison = false)
    {
        if (!_visible) return;
        _work?.Cancel();
        if (!reuseComparison) _comparison = null;
        var cached = _comparison;
        var section = (Section)SectionPicker.SelectedIndex;
        var response = DirectionPicker.SelectedIndex == 1;
        var unified = LayoutPicker.SelectedIndex == 1;
        var json = section == Section.Body && JsonSwitch.IsToggled;
        var ignored = _ignoredPaths;
        var work = _work = new CancellationTokenSource();
        var token = work.Token;

        BodyOptions.IsVisible = section == Section.Body;
        JsonOptions.IsVisible = json;
        LeftText.IsVisible = RightText.IsVisible = !unified;
        UnifiedText.IsVisible = unified;
        LeftText.Text = RightText.Text = UnifiedText.Text = "";
        SetSideNotes(null, null);
        NoticeLabel.Text = "Comparing…";
        try
        {
            var (comparison, display) = await Task.Run(async () =>
            {
                var result = cached ?? await CompareAsync(section, response, json, ignored, token).ConfigureAwait(false);
                return (result, Render(result, unified, token));
            }, token);
            if (!_visible || token.IsCancellationRequested || !ReferenceEquals(work, _work)) return;
            _comparison = comparison;
            SetSideNotes(comparison.Left.Note, comparison.Right.Note);
            NoticeLabel.Text = display.Notice;
            if (unified) UnifiedText.Text = display.Left;
            else
            {
                LeftText.Text = display.Left;
                RightText.Text = display.Right;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_visible && ReferenceEquals(work, _work)) NoticeLabel.Text = "The comparison could not be completed.";
            CrashLogger.Log("Traffic comparison", ex);
        }
        finally
        {
            if (ReferenceEquals(work, _work)) _work = null;
            work.Dispose();
        }
    }

    private void SetSideNotes(string? left, string? right)
    {
        LeftNote.Text = left;
        RightNote.Text = right;
        LeftNote.IsVisible = left is not null;
        RightNote.IsVisible = right is not null;
    }

    private async Task<Comparison> CompareAsync(Section section, bool response, bool json, string ignored, CancellationToken token)
    {
        Side left;
        Side right;
        string? notice = null;
        if (section == Section.Body)
        {
            IgnorePaths? paths = null;
            if (json && !IgnorePaths.TryParse(ignored, out paths))
                return new(default, default, null, "Enter one valid JSON Pointer per line, starting with /. Use ~0 for ~ and ~1 for /.");

            left = await ReadBodyAsync(_left, response, token).ConfigureAwait(false);
            right = await ReadBodyAsync(_right, response, token).ConfigureAwait(false);
            if (left.Text is null || right.Text is null)
                return new(left, right, null, "Cannot compare both bodies. Any available text is shown without change markers.");
            if (paths is not null)
            {
                if (TryNormalizeJson(left.Text, paths, out var normalizedLeft, token) &&
                    TryNormalizeJson(right.Text, paths, out var normalizedRight, token))
                {
                    left = left with { Text = normalizedLeft };
                    right = right with { Text = normalizedRight };
                    notice = "JSON structure · object keys sorted, array order preserved, numbers compared as written.";
                }
                else notice = "JSON structure unavailable (invalid or oversized JSON). Comparing original text; paths were not ignored.";
            }
        }
        else if (section == Section.Headers)
        {
            left = Headers(_left, response, token);
            right = Headers(_right, response, token);
            if (left.Text is null || right.Text is null)
                return new(left, right, null, "Cannot compare both sets of headers. Captured headers are shown without change markers.");
        }
        else
        {
            left = new(Status(_left, response), response && _left.StatusCode <= 0 ? MissingResponse(_left) : null);
            right = new(Status(_right, response), response && _right.StatusCode <= 0 ? MissingResponse(_right) : null);
        }

        return new(left, right, CompareLines(left.Text!, right.Text!, token), notice);
    }

    private static string Status(RequestInfo request, bool response)
    {
        if (!response)
            return $"Method: {request.Method}\nURL: {request.Url}\nProtocol: {request.Protocol}";
        var result = $"Capture: {request.Status}";
        return request.StatusCode <= 0 ? result : string.Create(CultureInfo.InvariantCulture,
            $"{result}\nStatus code: {request.StatusCode}\nReason: {request.ReasonPhrase}\nProtocol: {request.ResponseProtocol}");
    }

    private static Side Headers(RequestInfo request, bool response, CancellationToken token)
    {
        if (response && request.StatusCode <= 0) return new(null, MissingResponse(request));
        var headers = response ? request.ResponseHeaders : request.RequestHeaders;
        if (headers.IsDefaultOrEmpty) return new("", "No headers captured.");
        var text = new StringBuilder();
        foreach (var header in headers)
        {
            token.ThrowIfCancellationRequested();
            if (text.Length > 0) text.Append('\n');
            text.Append(header.Key).Append(": ").Append(header.Value);
        }
        return new(text.ToString(), null);
    }

    private static async Task<Side> ReadBodyAsync(RequestInfo request, bool response, CancellationToken token)
    {
        if (response && request.StatusCode <= 0) return new(null, MissingResponse(request));
        var body = response ? request.ResponsePayload : request.RequestPayload;
        if (!body.HasBody)
            return !response && request.IsActive && body == default ? new(null, "Request body capture is pending.") : new("", "No body.");
        if (!body.IsAvailable) return new(null, body.StateText);
        if (body.StoredBytes == 0) return new("", "Captured body is empty.");
        if (body.StoredBytes > 512 * 1024) return new(null, "Body exceeds the 512 KiB comparison limit.");
        if (!BodyStorage.IsText(body)) return new(null, "Binary body cannot be compared as text.");
        try
        {
            if (body.StoredBytes is not int stored ||
                (body.InlineBytes?.Length ?? (body.Path is { } path ? new FileInfo(path).Length : -1)) != stored)
                return new(null, "The complete captured body is no longer available.");
            var preview = await BodyStorage.LoadTextPreviewAsync(body, token).ConfigureAwait(false);
            if (preview.IsTruncated || preview.Text.Length > MaxTextLength)
                return new(null, "Decoded text exceeds the comparison limit.");
            var text = preview.Text;
            if (text.Contains('\0')) return new(null, "Binary body cannot be compared as text.");
            return new(text, text.Length == 0 ? "Captured body is empty." : null);
        }
        catch (NotSupportedException ex) { return new(null, ex.Message); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return new(null, "The complete captured body is no longer available.");
        }
    }

    private static string MissingResponse(RequestInfo request) => request.IsActive
        ? "Waiting for a response at the time of selection." : "No response captured.";

    private static Display Render(Comparison comparison, bool unified, CancellationToken token)
    {
        var left = new Preview();
        var right = unified ? left : new Preview();
        string? summary = null;
        if (comparison.Diff is { Lines: { } lines } diff)
        {
            summary = diff.Equal ? "No text differences." : "− Left only · + Right only.";
            if (diff.Coarse) summary += " Large changes shown as blocks without exact line alignment.";
            if (unified)
            {
                foreach (var line in lines)
                {
                    token.ThrowIfCancellationRequested();
                    left.AddLine(Marker(line.Kind), line.Text.Span);
                    if (left.Truncated) break;
                }
            }
            else
            {
                for (var i = 0; i < lines.Count && !left.Truncated && !right.Truncated;)
                {
                    token.ThrowIfCancellationRequested();
                    if (lines[i].Kind == Change.Same)
                    {
                        left.AddLine(' ', lines[i].Text.Span);
                        right.AddLine(' ', lines[i++].Text.Span);
                        continue;
                    }
                    // Emit each changed block in both panes, padding the side with fewer lines.
                    var end = i;
                    var oldCount = 0;
                    while (end < lines.Count && lines[end].Kind != Change.Same)
                        if (lines[end++].Kind == Change.Removed) oldCount++;
                    var newCount = end - i - oldCount;
                    for (; i < end && !left.Truncated && !right.Truncated; i++)
                    {
                        var line = lines[i];
                        (line.Kind == Change.Removed ? left : right).AddLine(Marker(line.Kind), line.Text.Span);
                    }
                    for (var p = 0; p < Math.Abs(newCount - oldCount) && !left.Truncated && !right.Truncated; p++)
                        (oldCount < newCount ? left : right).AddLine(' ', []);
                }
            }
        }
        else
        {
            if (comparison.Diff is { } tooMany)
                summary = (tooMany.Equal ? "The displayed texts match." : "The displayed texts differ.") + " Line limit exceeded; showing text without change markers.";
            if (comparison.Left.Text is { } a)
            {
                if (unified) left.Add("Left capture:\n");
                left.Add(a);
            }
            if (comparison.Right.Text is { } b)
            {
                if (unified) right.Add(comparison.Left.Text is null ? "Right capture:\n" : "\n\nRight capture:\n");
                right.Add(b);
            }
        }
        var notice = JoinNotice(comparison.Notice, summary);
        if (left.Truncated || right.Truncated) notice = JoinNotice(notice, "Large preview truncated.");
        return new(left.ToString(), unified ? "" : right.ToString(), notice);
    }

    private static char Marker(Change kind) => kind switch { Change.Added => '+', Change.Removed => '−', _ => ' ' };
    private static string JoinNotice(string? a, string? b) => a is null ? b ?? "" : b is null ? a : $"{a} {b}";

    private readonly record struct Side(string? Text, string? Note);
    private sealed record Comparison(Side Left, Side Right, LineDiff? Diff, string? Notice);
    private sealed record Display(string Left, string Right, string Notice);

    private sealed class Preview
    {
        private readonly StringBuilder _text = new();
        public bool Truncated { get; private set; }

        public void AddLine(char marker, ReadOnlySpan<char> line)
        {
            if (_text.Length != 0) Add("\n");
            Add(stackalloc char[] { marker, ' ' });
            Add(line);
        }

        public void Add(ReadOnlySpan<char> text)
        {
            if (Truncated) return;
            var length = Math.Min(PreviewLimit - _text.Length, text.Length);
            Truncated = length != text.Length;
            if (Truncated && length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
            _text.Append(text[..length]);
        }

        public override string ToString() => _text.ToString();
    }
}
