using System.Diagnostics;
using System.Text.Json;

namespace ProxyGuy.Services;

internal enum LabLifecycleSource
{
    LabLaunch,
    MauiWindow,
    AppWindowClosing,
    WindowDestroying,
    NativeCloseAfterShutdown,
    ApplicationQuit,
    Workspace,
    WinUI,
    AppDomain
}

// A best-effort evidence stream, not an authority on who sent a window message or killed a process.
internal static class LabLifecycle
{
    private static readonly Log? Instance = TryStart();

    // Suppress beforefieldinit so the platform entry point can start logging before MAUI initialization.
    static LabLifecycle() { }

    internal static void Start() { }
    internal static bool IsEnabled => Instance is not null;

    internal static void WindowCreated(ulong windowId) =>
        Instance?.Record(Event.WindowCreated, LabLifecycleSource.MauiWindow, windowId);
    internal static void WindowActivated(ulong windowId) =>
        Instance?.Record(Event.WindowActivated, LabLifecycleSource.MauiWindow, windowId);
    internal static void WindowDeactivated(ulong windowId) =>
        Instance?.Record(Event.WindowDeactivated, LabLifecycleSource.MauiWindow, windowId);
    internal static void WindowClosing(ulong windowId, bool closeDeferred) =>
        Instance?.Record(Event.WindowClosing, LabLifecycleSource.AppWindowClosing, windowId, flag: closeDeferred);
    internal static void WindowCloseResumed(ulong windowId) =>
        Instance?.Record(Event.WindowCloseResumed, LabLifecycleSource.NativeCloseAfterShutdown, windowId);
    internal static void WindowDestroyed(ulong windowId) =>
        Instance?.Record(Event.WindowDestroyed, LabLifecycleSource.WindowDestroying, windowId);

    internal static void ShutdownRequested(LabLifecycleSource source, ulong? windowId = null) =>
        Instance?.Record(Event.ShutdownRequested, source, windowId);
    internal static void ShutdownStarted() => Instance?.Record(Event.ShutdownStarted, LabLifecycleSource.Workspace);
    internal static void ShutdownCompleted(bool succeeded) =>
        Instance?.Record(Event.ShutdownCompleted, LabLifecycleSource.Workspace, flag: succeeded);
    internal static void ListenerStarted(int port) => Instance?.Record(Event.ListenerStarted, LabLifecycleSource.Workspace, number: port);
    internal static void ListenerStopped() => Instance?.Record(Event.ListenerStopped, LabLifecycleSource.Workspace);
    internal static void SetRecording(bool recording) => Instance?.Record(Event.RecordingChanged, LabLifecycleSource.Workspace, flag: recording);
    internal static void UiActivity() => Instance?.UiActivity();
    internal static void ProjectionFailed(Exception exception) =>
        Instance?.Record(Event.ProjectionFailed, LabLifecycleSource.Workspace, exception: exception);
    internal static void WinUiUnhandledException(Exception? exception) =>
        Instance?.Record(Event.UnhandledException, LabLifecycleSource.WinUI, exception: exception);

    private static Log? TryStart()
    {
        try
        {
            if (!AppProfile.IsIsolated) return null;
            var path = Environment.GetEnvironmentVariable("PROXYGUY_LIFECYCLE_PATH");
            var runId = Environment.GetEnvironmentVariable("PROXYGUY_RUN_ID");
            if (path is null || !Path.IsPathFullyQualified(path) || string.IsNullOrWhiteSpace(runId)) return null;

            using var process = Process.GetCurrentProcess();
            var log = new Log(path, runId, process.Id, process.StartTime.ToUniversalTime(),
                OperatingSystem.IsWindows() ? process.SessionId : null);
            return log.Start() ? log : null;
        }
        catch (Exception) { return null; } // Diagnostics must not interfere with launch.
    }

    private enum Event
    {
        ApplicationStarted, Heartbeat, WindowCreated, WindowActivated, WindowDeactivated,
        WindowClosing, WindowCloseResumed, WindowDestroyed, ShutdownRequested, ShutdownStarted,
        ShutdownCompleted, ListenerStarted, ListenerStopped, RecordingChanged, ProjectionFailed,
        UnhandledException, ProcessExit
    }

    private enum UiState { NotCreated, Created, Active, Inactive, Closing, Destroying }

    private sealed class Log(string path, string runId, int pid, DateTime processStartUtc, int? sessionId)
    {
        private readonly object _gate = new();
        private Timer? _heartbeat;
        private long _sequence;
        private long _lastActivityTicks;
        private long _lastUiActivityTicks;
        private long? _lastHeartbeatTicks;
        private string? _listenerId;
        private int? _listenerPort;
        private bool? _recording;
        private bool _stopped;
        private UiState _uiState;
        private LabLifecycleSource? _shutdownReason;

        internal bool Start()
        {
            Record(Event.ApplicationStarted, LabLifecycleSource.LabLaunch);
            if (_stopped) return false;

            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                Record(Event.UnhandledException, LabLifecycleSource.AppDomain, exception: args.ExceptionObject as Exception, flag: args.IsTerminating);
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                Record(Event.ProcessExit, LabLifecycleSource.AppDomain, number: Environment.ExitCode);
            _heartbeat = new Timer(static state => ((Log)state!).Record(Event.Heartbeat), this,
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
            return true;
        }

        internal void UiActivity() => Volatile.Write(ref _lastUiActivityTicks, Stopwatch.GetTimestamp());

        internal void Record(Event kind, LabLifecycleSource? source = null, ulong? windowId = null,
            Exception? exception = null, bool? flag = null, int? number = null)
        {
            lock (_gate)
            {
                if (_stopped) return;
                try
                {
                    var lastUiTicks = Volatile.Read(ref _lastUiActivityTicks);
                    var nowTicks = Stopwatch.GetTimestamp();
                    switch (kind)
                    {
                        case Event.Heartbeat: _lastHeartbeatTicks = nowTicks; break;
                        case Event.WindowCreated: _uiState = UiState.Created; break;
                        case Event.WindowActivated: _uiState = UiState.Active; break;
                        case Event.WindowDeactivated: _uiState = UiState.Inactive; break;
                        case Event.WindowClosing: _uiState = UiState.Closing; break;
                        case Event.WindowDestroyed:
                            _uiState = UiState.Destroying;
                            _shutdownReason ??= source;
                            break;
                        case Event.ShutdownRequested: _shutdownReason ??= source; break;
                        case Event.ListenerStarted:
                            _listenerId = Guid.NewGuid().ToString("D");
                            _listenerPort = number;
                            break;
                        case Event.ListenerStopped:
                            if (_listenerId is null) return;
                            break; // Include the stopped listener in its terminal event.
                        case Event.RecordingChanged:
                            if (_recording == flag) return;
                            _recording = flag;
                            break;
                    }
                    if (windowId.HasValue)
                    {
                        lastUiTicks = nowTicks;
                        Volatile.Write(ref _lastUiActivityTicks, nowTicks);
                    }
                    if (kind != Event.Heartbeat) _lastActivityTicks = nowTicks;
                    Write(kind, source, windowId, exception, flag, number, nowTicks, lastUiTicks);
                    if (kind == Event.ListenerStopped)
                    {
                        _listenerId = null;
                        _listenerPort = null;
                    }
                    if (kind == Event.ProcessExit) Stop();
                }
                catch (Exception) { Stop(); } // Do not propagate diagnostics failures into lifecycle callbacks.
            }
        }

        private void Stop()
        {
            _stopped = true;
            _heartbeat?.Dispose();
        }

        private void Write(Event kind, LabLifecycleSource? source, ulong? windowId, Exception? exception,
            bool? flag, int? number, long nowTicks, long lastUiTicks)
        {
            using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var json = new Utf8JsonWriter(file);
            json.WriteStartObject();
            json.WriteNumber("schemaVersion", 1);
            json.WriteString("event", kind.ToString());
            json.WriteString("runId", runId);
            json.WriteString("correlationId", runId);
            json.WriteNumber("pid", pid);
            json.WriteString("processStartUtc", processStartUtc.ToString("O"));
            if (sessionId is int session) json.WriteNumber("sessionId", session); else json.WriteNull("sessionId");
            json.WriteNumber("seq", ++_sequence);
            json.WriteString("utc", DateTime.UtcNow.ToString("O"));
            json.WriteNumber("monotonicTicks", nowTicks);
            json.WriteNumber("monotonicFrequency", Stopwatch.Frequency);
            json.WriteString("startReason", nameof(LabLifecycleSource.LabLaunch));
            json.WriteString("shutdownReason", _shutdownReason?.ToString());
            json.WriteString("source", source?.ToString());
            if (windowId is ulong id) json.WriteNumber("windowId", id); else json.WriteNull("windowId");
            json.WriteNumber("lastActivityTicks", Math.Max(_lastActivityTicks, lastUiTicks));
            if (lastUiTicks != 0) json.WriteNumber("lastUiActivityTicks", lastUiTicks); else json.WriteNull("lastUiActivityTicks");
            if (_lastHeartbeatTicks is long heartbeat) json.WriteNumber("lastHeartbeatTicks", heartbeat); else json.WriteNull("lastHeartbeatTicks");
            json.WriteBoolean("listenerRunning", _listenerId is not null && kind != Event.ListenerStopped);
            json.WriteString("listenerId", _listenerId);
            if (_listenerPort is int port) json.WriteNumber("listenerPort", port); else json.WriteNull("listenerPort");
            if (_recording is bool recording) json.WriteBoolean("recording", recording); else json.WriteNull("recording");
            json.WriteString("uiState", _uiState.ToString());
            if (exception is not null)
            {
                json.WriteString("exceptionType", exception.GetType().FullName);
                json.WriteNumber("hResult", exception.HResult);
            }
            if (kind == Event.WindowClosing && flag is bool deferred) json.WriteBoolean("closeDeferred", deferred);
            if (kind == Event.ShutdownCompleted && flag is bool succeeded) json.WriteBoolean("succeeded", succeeded);
            if (kind == Event.UnhandledException && flag is bool terminating) json.WriteBoolean("isTerminating", terminating);
            if (kind == Event.ProcessExit && number is int exitCode) json.WriteNumber("exitCode", exitCode);
            json.WriteEndObject();
            json.Flush();
            file.WriteByte((byte)'\n');
        }
    }
}
