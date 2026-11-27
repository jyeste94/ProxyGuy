using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxyGuy.Helpers;
using ProxyGuy.Models;
using ProxyGuy.Services;

namespace ProxyGuy.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly ProxyServerService _proxyService;
    private readonly TrafficSession _session;
    private readonly BodyStorage _bodies;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly WorkspaceMetrics? _metrics = WorkspaceMetrics.TryCreate();
    private readonly Dictionary<string, DomainEntry> _domains = new(StringComparer.Ordinal);
    private static UiPreferences Workspace => UiPreferences.Current;
    private FilterRequest? _requestedFilter;
    private long _filterVersion, _lastAppliedSnapshot, _lastAppliedDomains;
    private TrafficOrder _order = new("ID", false);
    private Task? _projection;
    private int _retained, _active, _domainCount;
    private long _evicted;
    private long _coalesced;
    private (int Visible, int Retained, int Selected, int Domains, int Active, long Evicted)? _statusCounts;
    private double _lastUiMs;
    private bool _initialized;
    private bool _updatingSelection;

    public RequestInspectorViewModel Inspector { get; } = new();
    public RequestInspectorViewModel SecondaryInspector { get; } = new();
    public ThrottleManager ThrottleManager => ThrottleManager.Instance;
    public ObservableCollection<DomainEntry> VisibleDomains { get; } = [];
    public ObservableCollection<string> SavedFilterNames { get; } = [];
    internal IReadOnlyList<long> SelectedIds { get; private set; } = [];
    public string[] Sources { get; } = ["All Traffic", "HTTP", "HTTPS", "Active", "Errors", "Pinned"];
    public string[] MethodOptions { get; } = ["All", "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS"];
    public string[] StatusOptions { get; } = ["All", "Successful", "Redirects", "Errors", "Pending", "1xx", "2xx", "3xx", "4xx", "5xx"];
    public string[] TimeRangeOptions { get; } = ["All", "Last 5m", "Last 15m", "Last 1h", "Today"];
    public int[] RetentionOptions { get; } = [10_000, 50_000, 100_000];
    public string[] InspectorLayouts { get; } = ["Bottom", "Right", "Expanded", "Hidden"];
    public string[] InspectorModes { get; } = ["Single", "Side by side", "Stacked"];
    public bool SupportsSystemProxy => OperatingSystem.IsWindows() && !AppProfile.IsIsolated;
    internal Func<int>? RealizedRows { get; set; }
    internal WorkspaceMetrics? Metrics => _metrics;
    internal long EvictedRequests => _evicted;
    public event Action? FocusSidebarFilterRequested;
    public event Action? FocusTrafficFilterRequested;
    public event Action<bool>? JumpRequested;
    internal event Action<long>? FollowRequested;
    public event Action? RestoreSelectionRequested;
    internal event Action<bool>? ProjectionChanging;
    internal event Action? ProjectionChanged;

    public RequestRows VisibleRequests { get; } = new();
    public bool HasNoVisibleRequests => VisibleRequests.Count == 0;
    public string EmptyTrafficText => _retained != 0 ? "No requests match the current filters." :
        !IsListening ? "Start the proxy and point a client to its loopback endpoint." :
        IsRecording ? "Waiting for traffic from a client configured for this proxy." : "Recording is paused.";
    [ObservableProperty] private RequestItem? currentRequest;
    [ObservableProperty] private DomainEntry? selectedDomain;
    [ObservableProperty] private string? selectedDomainKey;
    [ObservableProperty] private string selectedSource = "All Traffic";
    [ObservableProperty] private string filterText = "";
    [ObservableProperty] private string urlFilter = "";
    [ObservableProperty] private string methodFilter = "All";
    [ObservableProperty] private string statusFilter = "All";
    [ObservableProperty] private string contentTypeFilter = "";
    [ObservableProperty] private string selectedTimeRange = "All";
    [ObservableProperty] private string minResponseKb = "";
    [ObservableProperty] private string maxResponseKb = "";
    [ObservableProperty] private bool useRegexFilter;
    [ObservableProperty] private string filterError = "";
    [ObservableProperty] private string searchProgress = "";
    [ObservableProperty] private bool showAdvancedFilters;
    [NotifyPropertyChangedFor(nameof(EmptyTrafficText))]
    [ObservableProperty] private bool isListening;
    [ObservableProperty] private bool showWorkspaceSettings;
    [ObservableProperty] private bool showWorkspaceTools;
    [ObservableProperty] private string diagnosticsText = "";
    [NotifyPropertyChangedFor(nameof(EmptyTrafficText))]
    [ObservableProperty] private bool isRecording = true;
    [ObservableProperty] private bool isSystemProxyEnabled;
    [ObservableProperty] private bool takeOverSystemProxy;
    [ObservableProperty] private string portText = "9090";
    [ObservableProperty] private bool isBusy = true;
    [ObservableProperty] private bool canEditProxy;
    [ObservableProperty] private bool domainsByRecentActivity;
    [ObservableProperty] private bool isSidebarCollapsed;
    [ObservableProperty] private bool isDenseRows;
    [ObservableProperty] private bool followLive;
    [ObservableProperty] private int newRequests;
    [ObservableProperty] private string listeningStatusText = "Stopped";
    [ObservableProperty] private string statusSummary = "No requests";
    [ObservableProperty] private string? notice;
    [ObservableProperty] private string theme = "System";
    [ObservableProperty] private string inspectorLayout = "Bottom";
    [ObservableProperty] private string inspectorMode = "Single";
    [ObservableProperty] private int retentionLimit = TrafficSession.DefaultCapacity;
    [ObservableProperty] private string retentionAgeMinutes = "";
    [ObservableProperty] private string memoryBudgetMb = "128";
    [ObservableProperty] private string bodyQuotaMb = "256";
    [ObservableProperty] private string? selectedSavedFilter;

    public MainViewModel(ProxyServerService proxyService, TrafficSession session, BodyStorage bodies)
    {
        _proxyService = proxyService;
        _session = session;
        _bodies = bodies;
        SecondaryInspector.ChooseDirectionCommand.Execute("Response");
        if (_metrics is not null)
            Inspector.PreviewMeasured = SecondaryInspector.PreviewMeasured = MeasureInspector;
    }

    public async Task InitializeAsync()
    {
        if (_initialized) return;
        _initialized = true;
        _proxyService.RecoverSystemProxy();
        Notice = _proxyService.Warning;
        Notice = await PersistenceService.LoadAsync() ?? Notice;
        if (!AppProfile.IsIsolated) PhpIntegrationManager.Instance.RecoverIntegration();
        if (_shutdown.IsCancellationRequested) return;
        LoadWorkspace();
        LabLifecycle.SetRecording(IsRecording);
        IsBusy = false;
        CanEditProxy = true;
        QueueFilter(immediate: true);
        _projection = Task.Run(() => ProjectAsync(_shutdown.Token));
    }

    internal void Close()
    {
        if (!_shutdown.IsCancellationRequested)
        {
            CaptureWorkspace();
            _shutdown.Cancel();
            Interlocked.Exchange(ref _requestedFilter, null)?.Cancel();
            UpdateInspectors(null);
            var wasListening = _proxyService.IsRunning;
            _proxyService.Close();
            if (wasListening && !_proxyService.IsRunning) LabLifecycle.ListenerStopped();
            _session.Clear();
        }
    }

    internal async Task ShutDownAsync()
    {
        LabLifecycle.ShutdownStarted();
        var completed = false;
        try
        {
            Close();
            await PersistenceService.SaveAsync();
            if (_projection != null) await _projection;
            if (_sessionFileWork != null) await _sessionFileWork;
            if (_metrics is not null) await _metrics.DisposeAsync();
            await _bodies.DisposeAsync();
            completed = true;
        }
        finally { LabLifecycle.ShutdownCompleted(completed); }
    }

    [RelayCommand]
    private void ExitApplication()
    {
        LabLifecycle.ShutdownRequested(LabLifecycleSource.ApplicationQuit);
        Application.Current?.Quit();
    }

    [RelayCommand]
    private async Task ToggleListening()
    {
        if (IsBusy || _sessionFileCancellation != null) return;
        IsBusy = true;
        CanEditProxy = false;
        var wasListening = _proxyService.IsRunning;
        try
        {
            if (_proxyService.IsRunning) _proxyService.Stop();
            else if (int.TryParse(PortText, out var port) && port is >= 1 and <= 65535)
                await _proxyService.StartAsync(port, TakeOverSystemProxy);
            else
            {
                Notice = "Enter a port from 1 to 65535.";
                return;
            }
            Notice = _proxyService.Warning;
        }
        catch (Exception ex)
        {
            Notice = "Proxy operation failed. See diagnostics.";
            CrashLogger.Log("Proxy lifecycle", ex);
        }
        finally
        {
            IsListening = _proxyService.IsRunning;
            if (!wasListening && IsListening) LabLifecycle.ListenerStarted(_proxyService.Port);
            else if (wasListening && !IsListening) LabLifecycle.ListenerStopped();
            IsSystemProxyEnabled = _proxyService.IsSystemProxyEnabled;
            IsBusy = false;
            CanEditProxy = !IsListening;
            UpdateListeningStatus();
        }
    }

    [RelayCommand]
    private void ToggleRecording() => IsRecording = !IsRecording;

    partial void OnIsRecordingChanged(bool value)
    {
        _session.Recording = value;
        LabLifecycle.SetRecording(value);
        UpdateListeningStatus();
    }

    private void UpdateListeningStatus() => ListeningStatusText = !IsListening ? "Stopped" :
        $"{(IsRecording ? "Recording" : "Recording paused")} · 127.0.0.1:{_proxyService.Port} · {(IsSystemProxyEnabled ? "System proxy" : "Manual proxy")}";

    [ObservableProperty] private bool confirmingClear;

    [RelayCommand] private void Clear() => ConfirmingClear = !ConfirmingClear;
    [RelayCommand] private void CancelClear() => ConfirmingClear = false;

    [RelayCommand]
    private async Task ConfirmClear()
    {
        if (!ConfirmingClear) return;
        ConfirmingClear = false;
        CancelExport();
        CancelOpenSession();
        if (_sessionFileWork != null) await _sessionFileWork;
        _session.Clear();
        SetSelection([]);
        SetRetainedCount(0);
        VisibleRequests.Reset([], null, new("ID", false), _session.Generation);
        OnPropertyChanged(nameof(HasNoVisibleRequests));
        SelectedDomainKey = null;
        SelectedDomain = null;
        NewRequests = 0;
        QueueFilter(immediate: true);
    }

    [RelayCommand] private void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;
    [RelayCommand] private void ToggleRowDensity() => IsDenseRows = !IsDenseRows;
    [RelayCommand] private void FocusSidebarFilter() { IsSidebarCollapsed = false; FocusSidebarFilterRequested?.Invoke(); }
    [RelayCommand] private void FocusTrafficFilter() => FocusTrafficFilterRequested?.Invoke();
    [RelayCommand]
    private void ToggleSettings()
    {
        ShowWorkspaceTools = false;
        ShowWorkspaceSettings = !ShowWorkspaceSettings;
    }

    [RelayCommand]
    private void ToggleTools()
    {
        ShowWorkspaceSettings = false;
        ShowWorkspaceTools = !ShowWorkspaceTools;
        if (ShowWorkspaceTools) UpdateDiagnostics();
    }

    private void UpdateDiagnostics() =>
        DiagnosticsText = $"Last UI apply: {_lastUiMs:F1} ms · {_coalesced:N0} coalesced revisions · {_bodies.ReservedBytes / 1048576d:F1} MiB body disk";
    [RelayCommand] private void ToggleAdvancedFilters() => ShowAdvancedFilters = !ShowAdvancedFilters;
    [RelayCommand] private void JumpToFirst() { FollowLive = false; JumpRequested?.Invoke(false); }
    [RelayCommand] private void JumpToLatest() { NewRequests = 0; JumpRequested?.Invoke(true); }

    partial void OnFollowLiveChanged(bool value)
    {
        if (!value) return;
        // Keep the user's chosen order; follow the newest matching ID in that order.
        JumpToLatest();
    }

    [RelayCommand]
    private void SortTraffic(string column)
    {
        if (string.IsNullOrEmpty(column)) return;
        _order = new(column, _order.Column == column && !_order.Descending);
        NewRequests = 0;
        QueueFilter(immediate: true);
    }

    [RelayCommand]
    private async Task OpenComposer(RequestItem? requested)
    {
        var vm = new RequestComposerViewModel(IsListening ? _proxyService.Port : null);
        try
        {
            if ((requested ?? CurrentRequest) is { } row && _session.TryGet(row.Id, out var snapshot))
                await vm.LoadFromRequestAsync(snapshot);
            if (Shell.Current?.CurrentPage is { } page)
                await page.Navigation.PushModalAsync(new Views.RequestComposerPage(vm));
        }
        catch (Exception ex)
        {
            Notice = "Could not open the captured request in Composer.";
            CrashLogger.Log("Composer", ex);
        }
    }

    [RelayCommand]
    private async Task ComposeRequest()
    {
        if (Shell.Current?.CurrentPage is { } page)
            await page.Navigation.PushModalAsync(new Views.RequestComposerPage(new RequestComposerViewModel(IsListening ? _proxyService.Port : null)));
    }

    [RelayCommand]
    private async Task CopyCurl(RequestItem? requested)
    {
        if ((requested ?? CurrentRequest) is not { } row || !_session.TryGet(row.Id, out var snapshot)) return;
        try { await Clipboard.SetTextAsync(await CurlHelper.GenerateCurlAsync(snapshot, _shutdown.Token)); }
        catch (InvalidOperationException ex) { Notice = ex.Message; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notice = "Captured body no longer available.";
            CrashLogger.Log("cURL export", ex);
        }
    }

    [RelayCommand]
    private async Task CopyUrl(RequestItem? row)
    {
        if ((row ?? CurrentRequest) is { } request) await Clipboard.SetTextAsync(request.Url);
    }

    [RelayCommand]
    private void TogglePin(RequestItem? row)
    {
        if ((row ?? CurrentRequest) is { } request && !_session.TogglePin(request.Id))
            Notice = "Could not pin the request (not retained or pin limit reached).";
    }

    [RelayCommand]
    private async Task DeleteSelected()
    {
        var ids = SelectedIds;
        if (ids.Count == 0) return;
        var page = Shell.Current?.CurrentPage;
        if (page != null && !await page.DisplayAlert("Delete selected requests?", $"Remove {ids.Count:N0} requests and their bodies.", "Delete", "Cancel")) return;
        _session.Remove(ids);
    }

    [RelayCommand] private void ShowDomain(DomainEntry? domain) { SelectedSource = "All Traffic"; SelectDomain(domain); }

    [RelayCommand]
    private async Task CopyDomain(DomainEntry? domain)
    {
        if ((domain?.Name ?? SelectedDomainKey) is { } host) await Clipboard.SetTextAsync(host);
    }

    [RelayCommand] private void EnableDomainSsl(DomainEntry? domain) => SetDomainSsl(domain, true);
    [RelayCommand] private void DisableDomainSsl(DomainEntry? domain) => SetDomainSsl(domain, false);

    private void SetDomainSsl(DomainEntry? domain, bool enabled)
    {
        if (domain == null || !Uri.TryCreate("https://" + domain.Name, UriKind.Absolute, out var uri) || uri.IdnHost.Contains(':')) return;
        var host = uri.IdnHost;
        var manager = SslManager.Instance;
        var rule = manager.Rules.FirstOrDefault(r => string.Equals(r.HostPattern, host, StringComparison.OrdinalIgnoreCase));
        if (rule != null) rule.IsEnabled = enabled;
        else if (enabled) manager.AddRule(host);
        if (!enabled && manager.ShouldDecrypt(host))
            Notice = "A matching wildcard SSL rule is still enabled.";
    }

    [RelayCommand]
    private void ToggleFavorite(DomainEntry? domain)
    {
        domain ??= SelectedDomain;
        if (domain == null) return;
        if (!Workspace.Favorites.Remove(domain.Name)) Workspace.Favorites.Add(domain.Name);
        domain.IsFavorite = Workspace.Favorites.Contains(domain.Name);
        if (!domain.IsFavorite && domain.Count == 0) _domains.Remove(domain.Name);
        UpdateDomainVisibility();
    }

    [RelayCommand]
    private async Task ClearDomain(DomainEntry? domain)
    {
        var key = domain?.Name ?? SelectedDomainKey;
        if (key == null || Shell.Current?.CurrentPage is not { } page) return;
        if (!await page.DisplayAlert("Clear domain?", $"Remove all requests for {key}.", "Clear", "Cancel")) return;
        _session.Remove(_session.SnapshotAuthority(key).Select(static info => info.Sequence));
    }

    [RelayCommand]
    private async Task SaveFilter()
    {
        if (string.IsNullOrWhiteSpace(UrlFilter) || Shell.Current?.CurrentPage is not { } page) return;
        var query = UrlFilter;
        var name = (await page.DisplayPromptAsync("Save search", "Name for this search", maxLength: 80))?.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;
        if (!Workspace.SavedFilters.ContainsKey(name)) SavedFilterNames.Add(name);
        Workspace.SavedFilters[name] = query;
    }

    [RelayCommand]
    private void ClearFilters()
    {
        UrlFilter = ContentTypeFilter = MinResponseKb = MaxResponseKb = "";
        MethodFilter = StatusFilter = SelectedTimeRange = "All";
        UseRegexFilter = false;
        SelectedSource = "All Traffic";
        SelectDomain(null);
    }

    partial void OnSelectedSavedFilterChanged(string? value)
    {
        if (value == null || !Workspace.SavedFilters.TryGetValue(value, out var query)) return;
        UseRegexFilter = false;
        UrlFilter = query;
        SelectedSavedFilter = null;
    }

    partial void OnSelectedSourceChanged(string value)
    {
        if (value == null) return;
        SelectDomain(null);
        QueueFilter(immediate: true);
    }

    partial void OnSelectedDomainChanged(DomainEntry? value)
    {
        if (!_updatingSelection && value != null) ShowDomain(value);
    }

    private void SelectDomain(DomainEntry? value)
    {
        _updatingSelection = true;
        SelectedDomainKey = value?.Name;
        SelectedDomain = value;
        _updatingSelection = false;
        QueueFilter(immediate: true, domainSelection: true);
    }

    partial void OnFilterTextChanged(string value) => UpdateDomainVisibility();
    partial void OnUrlFilterChanged(string value) => QueueFilter();
    partial void OnUseRegexFilterChanged(bool value) => QueueFilter();
    partial void OnMethodFilterChanged(string value) => QueueFilter(immediate: true);
    partial void OnStatusFilterChanged(string value) => QueueFilter(immediate: true);
    partial void OnContentTypeFilterChanged(string value) => QueueFilter();
    partial void OnSelectedTimeRangeChanged(string value) => QueueFilter(immediate: true);
    partial void OnMinResponseKbChanged(string value) => QueueFilter();
    partial void OnMaxResponseKbChanged(string value) => QueueFilter();

    internal bool IsProjecting { get; private set; }

    internal void SetSelection(IReadOnlyList<long> selected, long? newestSelected = null)
    {
        if (IsProjecting) return;
        UpdateSelection(selected, newestSelected ?? CurrentRequest?.Id);
        UpdateStatus();
    }

    private void UpdateSelection(IReadOnlyList<long> selected, long? preferred)
    {
        SelectedIds = selected;
        if (preferred is long id && selected.Contains(id) && _session.TryGet(id, out var current))
        {
            CurrentRequest = VisibleRequests.Model(current);
            return;
        }
        for (var i = selected.Count - 1; i >= 0; i--)
            if (_session.TryGet(selected[i], out var item))
            {
                CurrentRequest = VisibleRequests.Model(item);
                return;
            }
        CurrentRequest = null;
    }

    partial void OnCurrentRequestChanged(RequestItem? value)
    {
        var started = _metrics is not null && value is not null ? Stopwatch.GetTimestamp() : 0;
        UpdateInspectors(GetCurrentSnapshot());
        if (started != 0) _metrics!.Elapsed(WorkspaceMeasure.RequestSelection, started);
    }

    partial void OnInspectorLayoutChanged(string value) => UpdateInspectors(GetCurrentSnapshot());

    partial void OnInspectorModeChanged(string value)
    {
        if (FocusedMessage is not null) FocusedMessage = null;
        if (value != "Single") Inspector.ChooseDirectionCommand.Execute("Request");
        UpdateInspectors(GetCurrentSnapshot());
    }

    private RequestInfo? GetCurrentSnapshot() =>
        CurrentRequest != null && _session.TryGet(CurrentRequest.Id, out var info) ? info : null;

    private void UpdateInspectors(RequestInfo? info)
    {
        if (InspectorLayout == "Hidden") info = null;
        if (FocusedMessage is { } direction)
        {
            if (InspectorMode == "Single") Inspector.ChooseDirectionCommand.Execute(direction);
            Inspector.Select(InspectorMode == "Single" || direction == "Request" ? info : null);
            SecondaryInspector.Select(InspectorMode != "Single" && direction == "Response" ? info : null);
            return;
        }
        Inspector.Select(info);
        SecondaryInspector.Select(InspectorMode != "Single" ? info : null);
    }

    private sealed record FilterRequest(string? Domain, string Source, string Method, string Status, string Query, bool Regex,
        string ContentType, string TimeRange, string Min, string Max, TrafficOrder Order, long Due, CancellationTokenSource Cancellation,
        IReadOnlySet<string>? Excluded, long Started, int DebounceMs, bool DomainSelection, UrlScope? Structure, long Version)
    {
        public CancellationToken Token { get; } = Cancellation.Token;
        public void Cancel() { Cancellation.Cancel(); Cancellation.Dispose(); }
        public TrafficFilter Compile() => new(Domain, Source, Method, Status, Query, Regex, ContentType, TimeRange, Min, Max, Excluded, Structure);
    }

    private void QueueFilter(bool immediate = false, bool domainSelection = false)
    {
        if (_shutdown.IsCancellationRequested) return;
        var debounce = immediate ? 0 : 90;
        var next = new FilterRequest(_structureScope?.Authority ?? SelectedDomainKey, SelectedSource ?? "All Traffic", MethodFilter ?? "All",
            StatusFilter ?? "All", UrlFilter ?? "", UseRegexFilter, ContentTypeFilter ?? "", SelectedTimeRange ?? "All",
            MinResponseKb ?? "", MaxResponseKb ?? "", _order,
            Environment.TickCount64 + debounce, new CancellationTokenSource(),
            _excludedAuthorities.Count == 0 ? null : new HashSet<string>(_excludedAuthorities, StringComparer.Ordinal),
            _metrics != null ? Stopwatch.GetTimestamp() : 0, debounce, domainSelection, _structureScope, ++_filterVersion);
        Interlocked.Exchange(ref _requestedFilter, next)?.Cancel();
        SearchProgress = "";
    }

    private async Task ProjectAsync(CancellationToken stop)
    {
        var activeFilter = new TrafficFilter(null, "All Traffic", null, null, "", false, "", "All", "", "");
        var activeOrder = new TrafficOrder("ID", false);
        string? authority = null;
        FilterRequest? processed = null;
        string error = "";
        var force = false;
        var timeRefresh = Environment.TickCount64 + 1000;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(33));
        try
        {
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
            {
                var request = Volatile.Read(ref _requestedFilter);
                var tick = Environment.TickCount64;
                var newFilter = request != null && !ReferenceEquals(request, processed) && request.Due <= tick;
                var measure = newFilter ? _metrics : null;
                var phase = measure != null ? Stopwatch.GetTimestamp() : 0;
                if (newFilter)
                {
                    processed = request;
                    measure?.Record(WorkspaceMeasure.FilterDebounce, request!.DebounceMs);
                    measure?.Record(WorkspaceMeasure.FilterSchedule, tick - request!.Due);
                    try
                    {
                        activeFilter = request!.Compile();
                        activeOrder = request.Order;
                        authority = request.Domain;
                        error = "";
                        force = true;
                    }
                    catch (Exception ex) when (ex is ArgumentException or FormatException or NotSupportedException)
                    {
                        error = ex.Message;
                    }
                }
                measure?.Elapsed(WorkspaceMeasure.FilterCompile, phase);
                if (activeFilter.ReadsBodies && !ReferenceEquals(request, processed)) continue;
                if (activeFilter.IsTimeRelative && !activeFilter.ReadsBodies && tick >= timeRefresh)
                {
                    force = true;
                    timeRefresh = tick + 1000;
                }
                if (measure != null) phase = Stopwatch.GetTimestamp();
                var change = _session.TakeChanges(force, authority, activeFilter.RequiredMethod, Volatile.Read(ref _lastAppliedDomains));
                measure?.Elapsed(WorkspaceMeasure.FilterCandidates, phase);
                force = false;
                if (change == null && !newFilter) continue;

                var matches = new List<RequestInfo>();
                RequestInfo[]? replacement = null;
                Dictionary<long, RequestInfo>? orderedLookup = null;
                var now = DateTime.UtcNow;
                using var bodySearch = activeFilter.ReadsBodies && request != null
                    ? CancellationTokenSource.CreateLinkedTokenSource(stop, request.Token) : null;
                var bodyToken = bodySearch?.Token ?? stop;
                try
                {
                    if (change != null)
                    {
                        var progressAt = Environment.TickCount64 + 200;
                        var examined = 0;
                        var all = activeFilter.MatchesEverything;
                        if (measure != null) phase = Stopwatch.GetTimestamp();
                        if (!all || !change.Reset) foreach (var entry in change.Changed)
                        {
                            if (stop.IsCancellationRequested ||
                                (newFilter && !ReferenceEquals(request, Volatile.Read(ref _requestedFilter)))) break;
                            var match = all || (bodySearch == null ? activeFilter.Matches(entry, now) :
                                await activeFilter.MatchesAsync(entry, now, bodyToken).ConfigureAwait(false));
                            if (match) matches.Add(entry);
                            if (bodySearch != null && change.Reset)
                            {
                                examined++;
                                if (Environment.TickCount64 >= progressAt)
                                {
                                    await MainThread.InvokeOnMainThreadAsync(() =>
                                    {
                                        if (!bodyToken.IsCancellationRequested && ReferenceEquals(_requestedFilter, request))
                                            SearchProgress = $"Searching bodies · {examined:N0}/{change.Changed.Length:N0}";
                                    });
                                    progressAt = Environment.TickCount64 + 200;
                                }
                            }
                        }
                        measure?.Elapsed(WorkspaceMeasure.FilterEvaluate, phase);
                        if ((newFilter || bodySearch != null) && !ReferenceEquals(request, Volatile.Read(ref _requestedFilter)))
                        {
                            force = true;
                            continue;
                        }
                        if (change.Reset)
                        {
                            if (measure != null) phase = Stopwatch.GetTimestamp();
                            replacement = all ? change.Changed : matches.ToArray();
                            measure?.Elapsed(WorkspaceMeasure.FilterProjection, phase);
                            if (measure != null) phase = Stopwatch.GetTimestamp();
                            activeOrder.SortProjection(replacement);
                            measure?.Elapsed(WorkspaceMeasure.FilterOrder, phase);
                            if (activeOrder.Column != "ID")
                            {
                                orderedLookup = new(replacement.Length);
                                foreach (var row in replacement) orderedLookup.Add(row.Sequence, row);
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (bodyToken.IsCancellationRequested)
                {
                    force = true;
                    continue;
                }
                catch (RegexMatchTimeoutException)
                {
                    error = "Regex timed out. Simplify the pattern.";
                    activeFilter = new(null, "All Traffic", null, null, "", false, "", "All", "", "");
                    authority = null;
                    force = true;
                    continue;
                }

                var dispatch = _metrics != null ? Stopwatch.GetTimestamp() : 0;
                await MainThread.InvokeOnMainThreadAsync(() =>
                {
                    if (stop.IsCancellationRequested) return;
                    if ((newFilter || bodySearch != null) && request?.Version != _requestedFilter?.Version)
                    {
                        force = true;
                        return;
                    }
                    FilterError = error;
                    if (change == null || change.Generation != _session.Generation ||
                        change.SnapshotVersion <= _lastAppliedSnapshot) return;
                    SearchProgress = "";
                    var started = Stopwatch.GetTimestamp();
                    if (dispatch != 0) _metrics!.Elapsed(WorkspaceMeasure.Dispatch, dispatch);
                    Apply(change, activeOrder, matches, replacement, orderedLookup);
                    _lastAppliedSnapshot = change.SnapshotVersion;
                    Volatile.Write(ref _lastAppliedDomains, change.DomainVersion);
                    _lastUiMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if (_metrics is { } metrics)
                    {
                        metrics.Record(WorkspaceMeasure.Batch, _lastUiMs);
                        metrics.Record(WorkspaceMeasure.DirtyRows, change.Changed.Length);
                        if (RealizedRows is { } count) metrics.Record(WorkspaceMeasure.RealizedRows, count());
                        metrics.Record(WorkspaceMeasure.RowModels, VisibleRequests.CachedModels);
                        metrics.Record(WorkspaceMeasure.RowModelsCreated, VisibleRequests.ModelsCreated);
                        metrics.SetSession(_retained, _coalesced, _bodies.ReservedBytes);
                        if (newFilter && request is { Started: > 0 })
                        {
                            metrics.Elapsed(WorkspaceMeasure.Filter, request.Started);
                            metrics.Record(WorkspaceMeasure.FilterApply, _lastUiMs);
                            if (request.DomainSelection) metrics.Elapsed(WorkspaceMeasure.DomainSelection, request.Started);
                        }
                    }
                    if (ShowWorkspaceTools) UpdateDiagnostics();
                });
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            LabLifecycle.ProjectionFailed(ex);
            CrashLogger.Log("Traffic projection", ex);
            MainThread.BeginInvokeOnMainThread(() => Notice = "Traffic display stopped updating. See diagnostics.");
        }
    }

    private long _lastProjectedId;

    private void Apply(TrafficChanges change, TrafficOrder order, List<RequestInfo> matches,
        RequestInfo[]? replacement, Dictionary<long, RequestInfo>? orderedLookup)
    {
        IsProjecting = true;
        var wasEmpty = HasNoVisibleRequests;
        var selectionChanged = change.Reset;
        var added = 0;
        long newest = 0;
        try
        {
            ProjectionChanging?.Invoke(change.Reset);
            if (replacement != null)
                VisibleRequests.Reset(replacement, orderedLookup, order, change.Generation);
            else
            {
                var selected = SelectedIds;
                foreach (var id in change.Removed)
                    if (VisibleRequests.Remove(id) && selected.Contains(id)) selectionChanged = true;
                if (matches.Count != change.Changed.Length)
                {
                    var matched = new HashSet<long>(matches.Count);
                    foreach (var info in matches) matched.Add(info.Sequence);
                    foreach (var info in change.Changed)
                        if (!matched.Contains(info.Sequence) && VisibleRequests.Remove(info.Sequence) &&
                            selected.Contains(info.Sequence)) selectionChanged = true;
                }
                foreach (var info in matches)
                {
                    var inserted = VisibleRequests.Upsert(info, out var moved);
                    if (moved && selected.Contains(info.Sequence)) selectionChanged = true;
                    if (!inserted) continue;
                    if (info.Revision == 0 || info.Sequence > _lastProjectedId)
                    {
                        newest = Math.Max(newest, info.Sequence);
                        added++;
                    }
                    if (_metrics is { } metrics && info.CapturedTimestamp != 0)
                        metrics.Elapsed(WorkspaceMeasure.CaptureToUi, info.CapturedTimestamp);
                }
            }
            foreach (var info in change.Changed) _lastProjectedId = Math.Max(_lastProjectedId, info.Sequence);
            if (selectionChanged && SelectedIds.Count != 0)
            {
                UpdateSelection(SelectedIds.Where(id => VisibleRequests.IndexOf(id) >= 0).ToArray(), CurrentRequest?.Id);
                RestoreSelectionRequested?.Invoke();
            }
            if (CurrentRequest is { } current)
            {
                if (!_session.TryGet(current.Id, out var selected)) CurrentRequest = null;
                else UpdateInspectors(selected);
            }
            if (HasNoVisibleRequests != wasEmpty) OnPropertyChanged(nameof(HasNoVisibleRequests));
            ApplyDomains(change);
            SetRetainedCount(change.Retained);
            _active = change.Active;
            _domainCount = change.DomainCount;
            _evicted = change.Evicted;
            _coalesced = change.Coalesced;
            if (!FollowLive) NewRequests += added;
            else if (change.Reset) JumpRequested?.Invoke(true);
            else if (newest != 0) FollowRequested?.Invoke(newest);
            UpdateStatus();
            LabLifecycle.UiActivity();
        }
        finally
        {
            IsProjecting = false;
            ProjectionChanged?.Invoke();
        }
    }

    private void SetRetainedCount(int count)
    {
        var changed = (_retained == 0) != (count == 0);
        _retained = count;
        if (changed) OnPropertyChanged(nameof(EmptyTrafficText));
    }

    private void ApplyDomains(TrafficChanges change)
    {
        if (!change.ResetsDomains && change.Domains.Length == 0) return;
        _updatingSelection = true;
        if (change.ResetsDomains)
        {
            var authorities = change.Domains.Select(stats => stats.Authority).ToHashSet(StringComparer.Ordinal);
            foreach (var key in _domains.Keys.Where(key => !authorities.Contains(key) && !Workspace.Favorites.Contains(key)).ToArray())
                RemoveDomain(key);
            foreach (var favorite in Workspace.Favorites)
                if (!authorities.Contains(favorite) && _domains.TryGetValue(favorite, out var retained))
                {
                    var oldPosition = DomainsByRecentActivity ? VisibleDomains.IndexOf(retained) : -1;
                    retained.Count = retained.Active = retained.Errors = 0;
                    retained.LastActivity = default;
                    if (oldPosition >= 0)
                    {
                        var next = DomainPosition(retained, oldPosition);
                        if (next != oldPosition) VisibleDomains.Move(oldPosition, next);
                    }
                }
        }
        foreach (var stats in change.Domains)
        {
            var isNew = false;
            if (!_domains.TryGetValue(stats.Authority, out var domain))
            {
                if (stats.Total == 0) continue;
                domain = new() { Name = stats.Authority, IsFavorite = Workspace.Favorites.Contains(stats.Authority) };
                _domains.Add(domain.Name, domain);
                isNew = true;
            }
            if (stats.Total == 0 && !domain.IsFavorite)
            {
                RemoveDomain(domain.Name);
                continue;
            }
            var activityChanged = domain.LastActivity != stats.LastActivity;
            var oldPosition = !isNew && DomainsByRecentActivity && activityChanged ? VisibleDomains.IndexOf(domain) : -1;
            domain.Count = stats.Total;
            domain.Active = stats.Active;
            domain.Errors = stats.Errors;
            domain.LastActivity = stats.LastActivity;
            if (isNew && MatchesDomainSearch(domain))
                VisibleDomains.Insert(DomainPosition(domain), domain);
            else if (oldPosition >= 0)
            {
                var next = DomainPosition(domain, oldPosition);
                if (next != oldPosition) VisibleDomains.Move(oldPosition, next);
            }
        }
        _updatingSelection = false;
        if (SelectedDomain?.Name != SelectedDomainKey && SelectedDomainKey is { } keySelected &&
            _domains.TryGetValue(keySelected, out var restored) && MatchesDomainSearch(restored))
        {
            _updatingSelection = true;
            SelectedDomain = restored;
            _updatingSelection = false;
        }
    }

    private void RemoveDomain(string key)
    {
        if (!_domains.Remove(key, out var domain)) return;
        var position = DomainsByRecentActivity ? VisibleDomains.IndexOf(domain) : DomainPosition(domain);
        if (position >= 0 && position < VisibleDomains.Count && ReferenceEquals(VisibleDomains[position], domain))
            VisibleDomains.RemoveAt(position);
    }

    private bool MatchesDomainSearch(DomainEntry domain) => domain.Name.Contains(FilterText, StringComparison.OrdinalIgnoreCase);

    private int DomainPosition(DomainEntry target, int skip = -1)
    {
        var left = 0;
        var right = VisibleDomains.Count - (skip < 0 ? 0 : 1);
        while (left < right)
        {
            var mid = left + (right - left) / 2;
            if (CompareDomain(VisibleDomains[skip >= 0 && mid >= skip ? mid + 1 : mid], target) < 0) left = mid + 1;
            else right = mid;
        }
        return left;
    }

    private int CompareDomain(DomainEntry left, DomainEntry right)
    {
        var recent = DomainsByRecentActivity ? right.LastActivity.CompareTo(left.LastActivity) : 0;
        return recent != 0 ? recent : string.CompareOrdinal(left.Name, right.Name);
    }

    [RelayCommand] private void ToggleDomainOrder() => DomainsByRecentActivity = !DomainsByRecentActivity;
    partial void OnDomainsByRecentActivityChanged(bool value) => UpdateDomainVisibility();

    private void UpdateDomainVisibility()
    {
        _updatingSelection = true;
        try
        {
            VisibleDomains.Clear();
            foreach (var item in _domains.Values.Where(MatchesDomainSearch).Order(Comparer<DomainEntry>.Create(CompareDomain)))
                VisibleDomains.Add(item);
            SelectedDomain = VisibleDomains.FirstOrDefault(item => item.Name == SelectedDomainKey);
        }
        finally { _updatingSelection = false; }
    }

    private void UpdateStatus()
    {
        var counts = (VisibleRequests.Count, _retained, SelectedIds.Count, _domainCount, _active, _evicted);
        if (_statusCounts == counts) return;
        _statusCounts = counts;
        StatusSummary = $"{VisibleRequests.Count:N0} visible / {_retained:N0} retained · {SelectedIds.Count:N0} selected · {_domainCount:N0} domains · {_active:N0} active" +
            (_evicted > 0 ? $" · {_evicted:N0} evicted" : "");
    }

    private void LoadWorkspace()
    {
        IsDenseRows = Workspace.IsDenseRows;
        IsSidebarCollapsed = Workspace.SidebarCollapsed;
        PortText = Workspace.Port.ToString();
        TakeOverSystemProxy = SupportsSystemProxy && Workspace.TakeOverSystemProxy;
        RetentionLimit = Workspace.RetentionLimit;
        RetentionAgeMinutes = Workspace.RetentionAgeMinutes > 0 ? Workspace.RetentionAgeMinutes.ToString() : "";
        MemoryBudgetMb = Workspace.MemoryBudgetMb.ToString();
        BodyQuotaMb = Workspace.BodyQuotaMb.ToString();
        InspectorLayout = Workspace.InspectorLayout;
        InspectorMode = Workspace.InspectorMode is "Side by side" or "Stacked" ? Workspace.InspectorMode : "Single";
        Theme = Workspace.Theme;
        ApplyTheme();
        ApplyRetention();
        LoadBodyCapture();
        foreach (var favorite in Workspace.Favorites) _domains.Add(favorite, new() { Name = favorite, IsFavorite = true });
        UpdateDomainVisibility();
        foreach (var name in Workspace.SavedFilters.Keys.Order(StringComparer.OrdinalIgnoreCase)) SavedFilterNames.Add(name);
    }

    internal void CaptureWorkspace()
    {
        if (!_initialized) return;
        Workspace.IsDenseRows = IsDenseRows;
        Workspace.SidebarCollapsed = IsSidebarCollapsed;
        if (int.TryParse(PortText, out var port) && port is >= 1 and <= 65535) Workspace.Port = port;
        Workspace.TakeOverSystemProxy = TakeOverSystemProxy;
        Workspace.InspectorLayout = InspectorLayout;
        Workspace.InspectorMode = InspectorMode;
        Workspace.Theme = Theme;
    }

    partial void OnThemeChanged(string value) => ApplyTheme();
    private void ApplyTheme()
    {
        if (Application.Current is { } app)
            app.UserAppTheme = Theme switch { "Light" => AppTheme.Light, "Dark" => AppTheme.Dark, _ => AppTheme.Unspecified };
    }

    [RelayCommand]
    private void ApplyRetention()
    {
        if ((!string.IsNullOrWhiteSpace(RetentionAgeMinutes) && (!int.TryParse(RetentionAgeMinutes, out var minutes) || minutes is < 1 or > 10080)) ||
            !int.TryParse(MemoryBudgetMb, out var memory) || memory is < 16 or > 2048 ||
            !int.TryParse(BodyQuotaMb, out var quota) || quota is < 8 or > 4096)
        {
            Notice = "Retention: age blank or 1–10080 min; memory 16–2048 MiB; body disk quota 8–4096 MiB.";
            return;
        }
        Workspace.RetentionAgeMinutes = int.TryParse(RetentionAgeMinutes, out var age) ? age : 0;
        Workspace.RetentionLimit = RetentionLimit;
        Workspace.MemoryBudgetMb = memory;
        Workspace.BodyQuotaMb = quota;
        _session.Configure(RetentionLimit, age > 0 ? TimeSpan.FromMinutes(age) : null, memory * 1024L * 1024);
        _bodies.SetQuota(quota * 1024L * 1024);
    }
}

