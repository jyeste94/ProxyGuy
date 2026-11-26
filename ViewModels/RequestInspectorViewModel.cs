using System.Globalization;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxyGuy.Helpers;
using ProxyGuy.Models;

namespace ProxyGuy.ViewModels;

public sealed class RequestInspectorViewModel : ObservableObject
{
    private readonly BodySlot _request = new();
    private readonly BodySlot _response = new();
    private string _requestSection = "Overview";
    private string _responseSection = "Overview";
    private RequestInfo? _current;
    private string _direction = "Request";
    private string _notice = "";
    private string _codeText = "";
    private bool _isLoading;
    private IReadOnlyList<KeyValuePair<string, string>> _rows = [];
    private IReadOnlyList<JsonTreeRow> _jsonRows = [];
    private bool _treeFallback;
    internal Action<long>? PreviewMeasured { get; set; }

    public RequestInspectorViewModel()
    {
        ChooseDirectionCommand = new RelayCommand<string>(ChooseDirection);
        ChooseSectionCommand = new RelayCommand<string>(ChooseSection);
        ExpandJsonTreeCommand = new AsyncRelayCommand(ExpandJsonTreeAsync);
        CollapseJsonTreeCommand = new RelayCommand(CollapseJsonTree);
    }

    public IRelayCommand<string> ChooseDirectionCommand { get; }
    public IRelayCommand<string> ChooseSectionCommand { get; }
    public IAsyncRelayCommand ExpandJsonTreeCommand { get; }
    public IRelayCommand CollapseJsonTreeCommand { get; }
    public RequestInfo? Current => _current;
    public bool HasSelection => Current is not null;
    public bool HasNoSelection => !HasSelection;
    public string StatusText => Current is { StatusCode: > 0 } info ? $"{info.StatusCode} · {info.Status}" : Current?.Status ?? "";
    public string Direction => _direction;
    public bool IsRequest => Direction == "Request";
    public bool IsResponse => !IsRequest;
    public string Section => IsRequest ? _requestSection : _responseSection;
    private bool IsJsonSection => Section == "JSON Tree";
    private bool IsBodySection => Section is "Body" or "Pretty" or "Raw" or "JSON Tree" or "Hex";
    public bool ShowsCode => IsBodySection && (!IsJsonSection || _treeFallback);
    public bool ShowsRows => !IsBodySection;
    public bool ShowsTree => IsJsonSection && !_treeFallback;
    public bool CanExpandJsonTree => ShowsTree && !IsLoading && JsonRows.Count != 0 && JsonRows[0].CanExpand;
    public bool CanCollapseJsonTree => ShowsTree && !IsLoading && JsonRows.Count > 1;
    public string ExpandAllTreeHint => $"Expand up to {JsonTree.ExpandAllNodeLimit:N0} JSON nodes";
    public string Notice
    {
        get => _notice;
        private set { if (SetProperty(ref _notice, value)) OnPropertyChanged(nameof(HasNotice)); }
    }
    public bool HasNotice => Notice.Length != 0;
    public string CodeText { get => _codeText; private set => SetProperty(ref _codeText, value); }
    public bool IsLoading { get => _isLoading; private set => SetProperty(ref _isLoading, value); }
    public IReadOnlyList<KeyValuePair<string, string>> Rows { get => _rows; private set => SetProperty(ref _rows, value); }
    public IReadOnlyList<JsonTreeRow> JsonRows { get => _jsonRows; private set => SetProperty(ref _jsonRows, value); }

    private BodySlot ActiveSlot => IsRequest ? _request : _response;

    // The traffic projection calls Select on the UI thread for both selection and snapshot revisions.
    public void Select(RequestInfo? info)
    {
        if (ReferenceEquals(info, _current)) return;
        var sameExchange = info is not null && _current is not null &&
            info.Generation == _current.Generation && info.Sequence == _current.Sequence;

        _request.Update(info?.RequestPayload ?? default, sameExchange);
        _response.Update(info?.ResponsePayload ?? default, sameExchange);
        _current = info;
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(StatusText));
        if (!sameExchange)
        {
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(HasNoSelection));
        }
        UpdatePane();
    }

    private void ChooseDirection(string? direction)
    {
        if (direction is not ("Request" or "Response") || direction == Direction) return;
        _direction = direction;
        OnPropertyChanged(nameof(Direction));
        OnPropertyChanged(nameof(IsRequest));
        OnPropertyChanged(nameof(IsResponse));
        SectionChanged();
    }

    private void ChooseSection(string? section)
    {
        if (section is not ("Overview" or "Headers" or "Query" or "Cookies" or "Authorization" or "Body" or "Pretty" or "Raw" or "JSON Tree" or "Hex" or "Timing") ||
            section == Section || (IsResponse && section == "Query") || (IsRequest && section == "Timing")) return;
        if (IsRequest) _requestSection = section;
        else _responseSection = section;
        SectionChanged();
    }

    private void SectionChanged()
    {
        OnPropertyChanged(nameof(Section));
        UpdatePane();
        OnPropertyChanged(nameof(ShowsCode));
        OnPropertyChanged(nameof(ShowsTree));
        OnPropertyChanged(nameof(ShowsRows));
    }

    private void UpdatePane()
    {
        var active = ActiveSlot;
        var inactive = IsRequest ? _response : _request;
        inactive.Cancel();
        if (!IsJsonSection) active.CancelTreeWork();
        if (_current is null || (IsResponse && _current.StatusCode == 0) || !IsBodySection ||
            !active.Body.HasStoredBytes || (Section == "Raw" && !BodyStorage.IsText(active.Body)))
        {
            active.Cancel();
            RenderPane();
            return;
        }

        var hex = Section == "Hex";
        if (active.PreviewIsHex != hex)
        {
            active.Cancel();
            active.Preview = null;
            active.Error = null;
            active.PreviewIsHex = hex;
        }
        CancellationTokenSource? read = null;
        if (active.Preview is null && active.Error is null && active.Read is null)
            active.Read = read = new();
        if (IsJsonSection && active is { Preview: { IsBinary: false, IsTruncated: false, Text.Length: > 0 } preview, TreeParsed: false, TreeWork: null })
        {
            _ = RunTreeWorkAsync(active, token => JsonTree.Parse(preview.Text, token), tree =>
            {
                active.Tree = tree;
                active.TreeParsed = true;
            });
            return;
        }

        RenderPane();
        if (read is not null) _ = LoadAsync(active, read, hex);
    }

    private async Task LoadAsync(BodySlot slot, CancellationTokenSource read, bool hex)
    {
        var token = read.Token;
        var body = slot.Body;
        var started = PreviewMeasured is not null ? Stopwatch.GetTimestamp() : 0;
        try
        {
            var preview = await Task.Run(() => ReadPreviewAsync(body, hex, token), token);
            if (ReferenceEquals(read, slot.Read)) slot.Preview = preview;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (ReferenceEquals(read, slot.Read))
                slot.Error = "Stored body unavailable for preview (read or content decoding failed).";
        }
        finally
        {
            read.Dispose();
            if (ReferenceEquals(read, slot.Read))
            {
                slot.Read = null;
                UpdatePane();
                if (started != 0) PreviewMeasured?.Invoke(started);
            }
        }
    }

    private static async Task<BodyPreview> ReadPreviewAsync(CapturedBody body, bool hex, CancellationToken token)
    {
        if (!hex && BodyStorage.IsText(body))
        {
            try
            {
                var text = await BodyStorage.LoadTextPreviewAsync(body, token).ConfigureAwait(false);
                var truncated = text.IsTruncated || body.IsTruncated;
                if (!string.IsNullOrWhiteSpace(body.ContentType) || !text.Text.Contains('\0'))
                    return new(text.Text, false, truncated ? "Decoded prefix only" : "", truncated);
            }
            catch (Exception exception) when (exception is NotSupportedException or InvalidDataException)
            {
                // An unknown coding or an incomplete compressed stream is inspectable as encoded bytes.
            }
        }

        await using var stream = BodyStorage.OpenRead(body) ?? throw new IOException("Captured body has no storage.");
        var bytes = new byte[InspectorFormatting.HexPreviewBytes + 1];
        var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, token).ConfigureAwait(false);
        var shown = Math.Min(count, InspectorFormatting.HexPreviewBytes);
        var detail = shown < count ? $"First {shown:N0} bytes shown" : $"{shown:N0} bytes shown";
        return new(InspectorFormatting.Hex(bytes.AsSpan(0, shown)), true, detail, body.IsTruncated || shown < count);
    }

    private async Task RunTreeWorkAsync<T>(BodySlot slot, Func<CancellationToken, T> work, Action<T> apply)
    {
        using var operation = new CancellationTokenSource();
        var token = operation.Token;
        slot.TreeWork = operation;
        RenderPane();
        try
        {
            var result = await Task.Run(() => work(token), token);
            if (ReferenceEquals(operation, slot.TreeWork)) apply(result);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(operation, slot.TreeWork))
            {
                slot.TreeWork = null;
                RenderPane();
            }
        }
    }

    internal async Task<JsonTreeRow?> ChangeJsonRowAsync(JsonTreeRow row)
    {
        var slot = ActiveSlot;
        if (!ShowsTree || slot.TreeWork is not null || slot.Tree is not { } tree || !row.HasAction) return null;
        var index = tree.IndexOf(row);
        if (index < 0) return null;
        if (row.IsExpanded)
        {
            var collapsed = tree.Collapse(index);
            RenderPane();
            return collapsed;
        }

        await RunTreeWorkAsync(slot, token => JsonTree.ReadPage(row, token), page => tree.ApplyPage(index, page));
        return null;
    }

    private Task ExpandJsonTreeAsync()
    {
        var slot = ActiveSlot;
        return CanExpandJsonTree && slot.Tree is { } tree
            ? RunTreeWorkAsync(slot, tree.ExpandAll, tree.ApplyExpanded)
            : Task.CompletedTask;
    }

    private void CollapseJsonTree()
    {
        if (!CanCollapseJsonTree || ActiveSlot.Tree is not { } tree) return;
        tree.CollapseAll();
        RenderPane();
    }

    private void RenderPane()
    {
        var info = _current;
        var slot = ActiveSlot;
        var preview = slot.Preview;
        var fallback = IsJsonSection && (preview is { IsBinary: true } or { IsTruncated: true } || (slot.TreeParsed && slot.Tree is null));
        if (_treeFallback != fallback)
        {
            _treeFallback = fallback;
            OnPropertyChanged(nameof(ShowsCode));
            OnPropertyChanged(nameof(ShowsTree));
        }
        IsLoading = info is not null && IsBodySection && (slot.Read is not null || slot.TreeWork is not null);
        JsonRows = ShowsTree && slot.Tree is { } tree ? tree.Rows : [];
        OnPropertyChanged(nameof(CanExpandJsonTree));
        OnPropertyChanged(nameof(CanCollapseJsonTree));
        if (info is null)
        {
            Rows = [];
            CodeText = Notice = "";
            return;
        }

        var noResponse = IsResponse && info.StatusCode == 0;
        var missingMessage = info.IsActive ? "Waiting for a response" : "No response was captured";
        if (ShowsRows)
        {
            CodeText = "";
            var headers = IsRequest ? info.RequestHeaders : info.ResponseHeaders;
            Rows = Section switch
            {
                "Headers" => headers,
                "Query" => TrafficAuthority.ParseQuery(info.Authority.Path ?? info.Url).ToArray(),
                "Cookies" => InspectorFormatting.Cookies(headers, IsResponse).ToArray(),
                "Authorization" => AuthorizationHeaders(headers, IsResponse).ToArray(),
                "Timing" => [
                    new("Started UTC", info.Time.ToString("O", CultureInfo.InvariantCulture)),
                    new("Response headers UTC", info.ResponseStartedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "—"),
                    new("Completed UTC", info.CompletedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "—"),
                    new("Time to response headers", FormatDuration(info.Ttfb)),
                    new("Headers to completion", FormatDuration(info.Duration is { } total && info.Ttfb is { } start && total >= start ? total - start : null)),
                    new("Total time", FormatDuration(info.Duration))
                ],
                _ => Overview(info, slot.Body)
            };
            Notice = noResponse ? missingMessage : Rows.Count != 0 ? "" : Section switch
            {
                "Headers" => "No headers captured",
                "Query" => "No query parameters",
                "Cookies" => IsResponse ? "No Set-Cookie headers found" : "No cookies found",
                "Authorization" => "No authorization headers found",
                _ => ""
            };
            return;
        }

        Rows = [];
        if (noResponse)
        {
            CodeText = "";
            Notice = missingMessage;
            return;
        }

        var state = slot.Read is not null ? "Loading body…" : slot.Error ?? BodyState(info, slot.Body);
        if (IsJsonSection)
        {
            CodeText = fallback ? preview!.Text : "";
            Notice = preview switch
            {
                null => state,
                { IsBinary: true } => $"JSON Tree unavailable for a binary body · {preview.Detail} in hex",
                { IsTruncated: true } => "JSON Tree requires the complete decoded body. Showing the available prefix.",
                { Text.Length: 0 } => "Captured body is empty",
                _ when slot.TreeWork is not null => slot.TreeParsed ? "Updating JSON tree…" : "Parsing JSON…",
                _ when fallback => $"Invalid JSON or nesting beyond {JsonTree.MaxDepth} levels. Showing original decoded text.",
                _ when slot.Tree?.ReachedExpandAllLimit == true =>
                    $"Expand All stopped at {JsonTree.ExpandAllNodeLimit:N0} JSON nodes. Expand branches individually or show more items.",
                _ => ""
            };
            return;
        }

        if (Section == "Raw")
        {
            var head = InspectorFormatting.RawHead(info, IsResponse);
            var decoded = preview is { IsBinary: false };
            CodeText = decoded ? string.Concat(head, preview!.Text) : head;
            var bodyNote = decoded ? (preview!.IsTruncated ? "Decoded body prefix" : "Body shown as decoded text") :
                slot.Body.HasStoredBytes && (preview is { IsBinary: true } || !BodyStorage.IsText(slot.Body))
                    ? "Binary body not included; see Body for its hex preview"
                    : state;
            Notice = $"Reconstructed HTTP, not wire bytes · {bodyNote}";
        }
        else if (preview is null)
        {
            CodeText = "";
            Notice = state;
        }
        else if (preview.IsBinary)
        {
            CodeText = preview.Text;
            Notice = $"Hex preview of stored bytes · {preview.Detail}" + (slot.Body.IsTruncated ? " · retained prefix" : "");
        }
        else if (Section == "Pretty")
        {
            if (preview.Pretty is null)
            {
                var textToShow = preview.Text;
                var formatted = !preview.IsTruncated && InspectorFormatting.TryPrettyJson(preview.Text, slot.Body, out textToShow);
                preview.Pretty = (formatted, textToShow);
            }
            var (isFormatted, text) = preview.Pretty.Value;
            CodeText = text;
            Notice = preview.IsTruncated ? preview.Detail : isFormatted ? "Formatted JSON · decoded text" : "JSON formatting unavailable; showing original decoded text";
        }
        else
        {
            CodeText = preview.Text;
            Notice = preview.IsTruncated ? preview.Detail : preview.Text.Length == 0 ? "Captured body is empty" : "Decoded text";
        }
    }

    private static IEnumerable<KeyValuePair<string, string>> AuthorizationHeaders(
        IEnumerable<KeyValuePair<string, string>> headers, bool response)
    {
        foreach (var header in headers)
        {
            var name = header.Key;
            if (response
                ? name.Equals("WWW-Authenticate", StringComparison.OrdinalIgnoreCase) ||
                  name.Equals("Proxy-Authenticate", StringComparison.OrdinalIgnoreCase) ||
                  name.Equals("Authentication-Info", StringComparison.OrdinalIgnoreCase) ||
                  name.Equals("Proxy-Authentication-Info", StringComparison.OrdinalIgnoreCase)
                : name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                  name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase))
                yield return header;
        }
    }

    private IReadOnlyList<KeyValuePair<string, string>> Overview(RequestInfo info, CapturedBody body)
    {
        List<KeyValuePair<string, string>> rows = IsRequest
            ? [new("Method", info.Method), new("URL", info.Url), new("Target", InspectorFormatting.RequestTarget(info)),
                new("Protocol", OrUnknown(info.Protocol)), new("Captured at", info.Time.ToString("yyyy-MM-dd HH:mm:ss.fff 'UTC'", CultureInfo.InvariantCulture))]
            : [new("Status", StatusText), new("Reason", OrUnknown(info.ReasonPhrase)), new("Protocol", OrUnknown(info.ResponseProtocol)),
                new("Time to response headers", FormatDuration(info.Ttfb)), new("Total time", FormatDuration(info.Duration))];
        rows.Add(new("Body", IsResponse && info.StatusCode == 0 ? "Not received" : BodyState(info, body)));
        rows.Add(new("Content-Type", OrUnknown(body.ContentType)));
        rows.Add(new("Content-Encoding", OrUnknown(body.ContentEncoding)));
        rows.Add(new("Body size", FormatSize(IsRequest ? info.RequestSizeBytes : info.ResponseSizeBytes)));
        rows.Add(new("Declared bytes", FormatSize(body.DeclaredBytes)));
        rows.Add(new("Captured bytes", FormatSize(body.StoredBytes)));
        return rows;
    }

    private string BodyState(RequestInfo info, CapturedBody body) => body.State == Models.BodyState.Available ? "Captured body" :
        IsRequest && info.IsActive && body == default ? "Waiting for request body metadata" : body.StateText;

    private static string FormatDuration(TimeSpan? duration) => duration is { } time ? $"{time.TotalMilliseconds:N0} ms" : "—";
    private static string FormatSize(long? size) => size is >= 0 ? $"{size:N0}" : "Unknown";
    private static string OrUnknown(string? value) => string.IsNullOrEmpty(value) ? "Unknown" : value;

    private sealed record BodyPreview(string Text, bool IsBinary, string Detail, bool IsTruncated)
    {
        public (bool Formatted, string Text)? Pretty { get; set; }
    }

    private sealed class BodySlot
    {
        public CapturedBody Body;
        public CancellationTokenSource? Read;
        public BodyPreview? Preview;
        public bool PreviewIsHex;
        public string? Error;
        public CancellationTokenSource? TreeWork;
        public JsonTree? Tree;
        public bool TreeParsed;

        public void Update(CapturedBody body, bool sameExchange)
        {
            if (sameExchange && Body == body) return;
            Cancel();
            Body = body;
            Preview = null;
            Error = null;
            Tree = null;
            TreeParsed = false;
        }

        public void Cancel()
        {
            var read = Read;
            Read = null;
            read?.Cancel();
            CancelTreeWork();
        }

        public void CancelTreeWork()
        {
            var operation = TreeWork;
            TreeWork = null;
            operation?.Cancel();
        }
    }
}
