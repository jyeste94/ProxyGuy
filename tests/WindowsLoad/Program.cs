using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
switch (args)
{
    case ["origin", var directory]:
        await RunOrigin(directory);
        break;
    case ["load", var output, var origin, var port, var scenario, var rate, var seconds, var runId, var abort, var app, var runner]:
        return RunGuardedLoad(output, origin, int.Parse(port), scenario, int.Parse(rate), int.Parse(seconds), runId, abort, app, runner);
    case ["watch", var directory, var runId, var abort, var port, var app, var runner, var origin]:
        return await WatchRun(directory, runId, abort, int.Parse(port), app, runner, origin);
    case ["sample", var log, var exitMarker, .. var processes] when processes.Length != 0:
        await SampleProcesses(log, exitMarker, processes);
        break;
    case ["verify-har", var harPath, var originPath]:
        Console.WriteLine(VerifyHar(harPath, originPath));
        break;
    default:
        Console.Error.WriteLine("Commands: origin <directory> | load <directory> <originJson> <proxyPort> <scenario> <rate> <seconds> <runId> <abortEvent> <app> <runner> | watch <directory> <runId> <abortEvent> <port> <app> <runner> <origin> | sample <csv> <exitMarker> <role:pid:startUtcTicks|role:self>... | verify-har <file> <originJson>");
        return 2;
}
return 0;

static async Task RunOrigin(string directory)
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.AddServerHeader = false;
        options.Listen(IPAddress.Loopback, 0);
        options.Listen(IPAddress.Loopback, 0);
    });
    await using var app = builder.Build();
    var arrivals = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
    app.MapGet("/measure/{scenario}/{sequence:int}", async (HttpContext context, string scenario, int sequence) =>
    {
        arrivals.AddOrUpdate(scenario, 1, static (_, count) => count + 1);
        var path = context.Request.Path.Value!;
        if (!scenario.StartsWith("mix-", StringComparison.Ordinal)) return Results.Text(JsonBody(path), "application/json");
        return await MixedResponse(context, path, sequence);
    });
    app.MapGet("/__measure_counts/{scenario}", (string scenario) => arrivals.GetValueOrDefault(scenario));
    await app.StartAsync();
    using var process = Process.GetCurrentProcess();
    WriteJson(Path.Combine(directory, "origin.json"), new Origin(app.Urls.Order().ToArray(), process.Id, Identity.StartUtc(process)));
    await app.WaitForShutdownAsync();
}

static async Task<IResult> MixedResponse(HttpContext context, string path, int sequence)
{
    var body = JsonBody(path);
    switch (sequence % 16)
    {
        case 0:
            await Task.Delay(path == "/measure/mix-selection-pending/0" ? 5000 : 1250, context.RequestAborted);
            break;
        case 1:
            return Results.NoContent();
        case 2:
            return Results.Text(body, "application/json", statusCode: 503);
        case 3:
            using (var output = new MemoryStream())
            {
                using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
                    gzip.Write(Encoding.UTF8.GetBytes(body));
                context.Response.Headers.ContentEncoding = "gzip";
                return Results.Bytes(output.ToArray(), "application/json");
            }
        case 4:
            return Results.Text(string.Concat(body.AsSpan(0, body.Length - 1), ",\"data\":\"", new string('x', 64 * 1024), "\"}"), "application/json");
        case 5:
            context.Response.Headers.Append("X-ProxyGuy-Fixture", "alpha");
            context.Response.Headers.Append("X-ProxyGuy-Fixture", "beta");
            break;
    }
    return Results.Text(body, "application/json");
}

static async Task<string> ValidateMixedResponse(HttpResponseMessage response, string path, int sequence, CancellationToken token)
{
    var variant = sequence % 16;
    var expectedStatus = variant switch { 1 => 204, 2 => 503, _ => 200 };
    if ((int)response.StatusCode != expectedStatus) return "unexpected-fixture-status";
    if (variant == 1) return (await response.Content.ReadAsByteArrayAsync(token)).Length == 0 ? "ok" : "unexpected-fixture-body";
    var expected = JsonBody(path);
    if (variant == 3)
    {
        if (!response.Content.Headers.ContentEncoding.Contains("gzip")) return "missing-fixture-encoding";
        await using var body = await response.Content.ReadAsStreamAsync(token);
        await using var gzip = new GZipStream(body, CompressionMode.Decompress);
        using var text = new StreamReader(gzip);
        return string.Equals(await text.ReadToEndAsync(token), expected, StringComparison.Ordinal) ? "ok" : "wrong-body";
    }
    if (variant == 5 && (!response.Headers.TryGetValues("X-ProxyGuy-Fixture", out var headers) ||
            !headers.SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries)).SequenceEqual(["alpha", "beta"])))
        return "missing-fixture-headers";
    var content = await response.Content.ReadAsStringAsync(token);
    if (variant != 4) return string.Equals(content, expected, StringComparison.Ordinal) ? "ok" : "wrong-body";
    var prefix = expected[..^1] + ",\"data\":\"";
    return content.Length == prefix.Length + 64 * 1024 + 2 && content.StartsWith(prefix, StringComparison.Ordinal) &&
        content.EndsWith("\"}", StringComparison.Ordinal) && content.AsSpan(prefix.Length, 64 * 1024).IndexOfAnyExcept('x') < 0
        ? "ok" : "wrong-fixture-large-body";
}

static int VerifyHar(string path, string originPath)
{
    var origin = JsonSerializer.Deserialize<Origin>(File.ReadAllText(originPath), JsonOptions.Default)!;
    using var stream = File.OpenRead(path);
    using var document = JsonDocument.Parse(stream);
    var log = document.RootElement.GetProperty("log");
    var entries = log.GetProperty("entries");
    if (log.GetProperty("version").GetString() != "1.2" || entries.GetArrayLength() == 0)
        throw new InvalidDataException("The captured HAR is not a populated HAR 1.2 document.");
    foreach (var entry in entries.EnumerateArray())
    {
        var request = entry.GetProperty("request");
        if (request.GetProperty("method").GetString() != "GET" ||
            !Uri.TryCreate(request.GetProperty("url").GetString(), UriKind.Absolute, out var uri) ||
            !origin.Urls.Contains(uri.GetLeftPart(UriPartial.Authority), StringComparer.Ordinal) ||
            !uri.AbsolutePath.StartsWith("/measure/", StringComparison.Ordinal))
            throw new InvalidDataException("The HAR includes a request outside the controlled fixture.");
    }
    return entries.GetArrayLength();
}

static int RunGuardedLoad(string directory, string originPath, int proxyPort, string scenario, int rate, int seconds,
    string runId, string abortName, string appIdentity, string runnerIdentity)
{
    // A second fence survives a killed PowerShell runner while its generator is still draining.
    using var fence = new Mutex(false, $@"Global\ProxyGuy.WindowsMeasure.Load.{proxyPort}");
    try
    {
        if (!fence.WaitOne(0)) throw new InvalidOperationException($"A prior generator still owns proxy port {proxyPort}.");
    }
    catch (AbandonedMutexException) { } // The owner is already gone; this thread acquired the fence.
    try
    {
        return RunLoad(directory, originPath, proxyPort, scenario, rate, seconds, runId, abortName, appIdentity, runnerIdentity)
            .GetAwaiter().GetResult();
    }
    finally { fence.ReleaseMutex(); }
}

static async Task<int> RunLoad(string directory, string originPath, int proxyPort, string scenario, int rate, int seconds,
    string runId, string abortName, string appIdentity, string runnerIdentity)
{
    using var appProcess = Identity.Open(appIdentity);
    using var runnerProcess = Identity.Open(runnerIdentity);
    using var abort = new RunAbort(abortName, appProcess, runnerProcess);
    using var generator = Process.GetCurrentProcess();
    if (rate <= 0 || seconds <= 0 || !scenario.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
        throw new ArgumentException("A positive rate, duration and simple scenario name are required.");
    var origin = JsonSerializer.Deserialize<Origin>(File.ReadAllText(originPath), JsonOptions.Default)!;
    if (origin.Urls.Length != 2 || origin.Urls.Any(url => new Uri(url) is not { Scheme: "http", Host: "127.0.0.1" }))
        throw new ArgumentException("Both target authorities must be IPv4 loopback HTTP listeners.");
    var mixed = scenario.StartsWith("mix-", StringComparison.Ordinal);
    const int capacity = 512;
    using var client = new HttpClient(new SocketsHttpHandler
    {
        Proxy = new ExplicitProxy(new Uri($"http://127.0.0.1:{proxyPort}")),
        UseProxy = true,
        AllowAutoRedirect = false,
        UseCookies = false,
        MaxConnectionsPerServer = capacity
    }) { Timeout = TimeSpan.FromSeconds(8) };
    using var direct = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
    using var timer = new PacingTimer();
    var planned = checked(seconds * rate);
    var samples = new RequestSample[planned];
    var drain = new Task[capacity];
    var outstanding = 0;
    var maxOutstanding = 0;
    var frequency = Stopwatch.Frequency;
    var anchor = Stopwatch.GetTimestamp();
    var anchorUtc = DateTimeOffset.UtcNow;
    var start = anchor + frequency * 2;
    var end = start + frequency * seconds;
    DateTimeOffset ToUtc(long ticks) => anchorUtc.AddSeconds((double)(ticks - anchor) / frequency);
    double ToMs(long ticks) => ticks * 1000d / frequency;
    WriteJson(Path.Combine(directory, "window.json"), new
    {
        scenario, rate, requestedSeconds = seconds, planned, capacity, frequency,
        anchorTicks = anchor, anchorUtc, startTicks = start, startUtc = ToUtc(start), endTicks = end, endUtc = ToUtc(end),
        runId, pid = generator.Id, processStartUtc = Identity.StartUtc(generator),
        appPid = appProcess.Id, appProcessStartUtc = Identity.StartUtc(appProcess),
        originPid = origin.Pid, origin.Urls, timer.HighResolution
    });

    using var csv = new StreamWriter(Path.Combine(directory, "requests.csv"));
    csv.WriteLine("sequence,authorityIndex,scheduledTicks,startTicks,completedTicks,httpStatus,outcome");
    csv.Flush();
    var nextFlush = start + frequency;
    var visited = 0;
    var written = 0;
    for (var i = 0; i < planned; i++)
    {
        var scheduled = start + i * frequency / rate;
        timer.WaitUntil(scheduled, abort.Token);
        if (abort.Token.IsCancellationRequested) break;
        if (scheduled >= nextFlush)
        {
            WriteCompletedPrefix();
            csv.Flush();
            nextFlush += frequency;
        }
        samples[i].Scheduled = scheduled;
        visited++;
        if (Stopwatch.GetTimestamp() >= end)
        {
            samples[i].Outcome = "missed-window";
            continue;
        }
        if (Interlocked.Increment(ref outstanding) > capacity)
        {
            Interlocked.Decrement(ref outstanding);
            samples[i].Outcome = "at-capacity";
            continue;
        }
        maxOutstanding = Math.Max(maxOutstanding, Volatile.Read(ref outstanding));
        // A completed task may free capacity out of order. Reuse its slot without retaining completed tasks.
        var slot = i % capacity;
        while (drain[slot] is { IsCompleted: false }) slot = (slot + 1) % capacity;
        drain[slot] = Send(i);
    }
    timer.WaitUntil(end, abort.Token);
    await Task.WhenAll(drain.OfType<Task>());
    var finished = Stopwatch.GetTimestamp();

    // Query the origin directly and after drain; the probe never passes through ProxyGuy.
    int? originArrivals = null;
    string? originProbeError = null;
    try
    {
        if (!abort.Token.IsCancellationRequested)
            originArrivals = int.Parse(await direct.GetStringAsync($"{origin.Urls[0]}/__measure_counts/{scenario}", abort.Token));
    }
    catch (Exception error) { originProbeError = error.GetType().Name + ": " + error.Message; }

    WriteCompletedPrefix();
    csv.Flush();
    var seen = new ArraySegment<RequestSample>(samples, 0, visited);
    var starts = seen.Where(sample => sample.Start != 0).ToArray();
    var success = starts.Count(sample => sample.Outcome == "ok");
    var issuedInWindow = starts.Count(sample => sample.Start < end);
    var successInWindow = starts.Count(sample => sample.Outcome == "ok" && sample.Completed < end);
    var first = starts.Length == 0 ? (long?)null : starts.Min(sample => sample.Start);
    var last = starts.Length == 0 ? (long?)null : starts.Max(sample => sample.Start);
    var lastComplete = starts.Length == 0 ? (long?)null : starts.Max(sample => sample.Completed);
    var abortReason = abort.Reason;
    WriteJson(Path.Combine(directory, "summary.json"), new
    {
        scenario, runId, targetRequestsPerSecond = rate, requestedSeconds = seconds, planned, started = starts.Length,
        fixture = mixed ? "mixed" : "json",
        validWindow = abortReason is null, abortReason,
        scheduledBeforeStop = visited, rawRequestRows = written,
        startedInWindow = issuedInWindow, startedPerWindowSecond = (double)issuedInWindow / seconds,
        validated = success, validatedBeforeEnd = successInWindow,
        validatedPerWindowSecond = (double)successInWindow / seconds, originArrivals, originProbeError,
        clientErrors = starts.Length - success, unsent = planned - starts.Length,
        byOutcome = seen.GroupBy(sample => sample.Outcome!).ToDictionary(group => group.Key, group => group.Count()),
        httpStatuses = starts.Where(sample => sample.Status != 0).GroupBy(sample => sample.Status).ToDictionary(g => g.Key, g => g.Count()),
        firstStartTicks = first, lastStartTicks = last, lastCompletionTicks = lastComplete, drainedTicks = finished,
        firstStartUtc = first is long f ? ToUtc(f) : (DateTimeOffset?)null,
        lastStartUtc = last is long l ? ToUtc(l) : (DateTimeOffset?)null,
        lastCompletionUtc = lastComplete is long c ? ToUtc(c) : (DateTimeOffset?)null,
        elapsedFirstToLastStartMs = first is long firstTick && last is long lastTick ? ToMs(lastTick - firstTick) : (double?)null,
        elapsedFirstToLastCompletionMs = first is long firstSent && lastComplete is long lastResponse ? ToMs(lastResponse - firstSent) : (double?)null,
        postWindowDrainMs = abortReason is null ? ToMs(finished - end) : (double?)null, maxOutstanding,
        startLatenessMs = Percentiles(starts.Select(sample => ToMs(sample.Start - sample.Scheduled))),
        validatedRoundTripMs = Percentiles(starts.Where(sample => sample.Outcome == "ok").Select(sample => ToMs(sample.Completed - sample.Start)))
    });
    return abort.Reason is null ? 0 : 3;

    void WriteCompletedPrefix()
    {
        while (written < visited)
        {
            ref var sample = ref samples[written];
            // The sender publishes Completed last; out-of-order completions wait for the next flush.
            if (sample.Start != 0 && Volatile.Read(ref sample.Completed) == 0) break;
            csv.WriteLine($"{written},{written % origin.Urls.Length},{sample.Scheduled},{Cell(sample.Start)},{Cell(sample.Completed)},{Cell(sample.Status)},{sample.Outcome}");
            written++;
        }
    }

    async Task Send(int sequence)
    {
        var path = $"/measure/{scenario}/{sequence}";
        var uri = origin.Urls[sequence % origin.Urls.Length] + path;
        samples[sequence].Start = Stopwatch.GetTimestamp();
        if (samples[sequence].Start >= end || abort.Token.IsCancellationRequested)
        {
            samples[sequence].Start = 0;
            samples[sequence].Outcome = abort.Token.IsCancellationRequested ? "aborted-before-send" : "missed-window";
            Interlocked.Decrement(ref outstanding);
            return;
        }
        try
        {
            using var response = await client.GetAsync(uri, abort.Token).ConfigureAwait(false);
            samples[sequence].Status = (int)response.StatusCode;
            samples[sequence].Outcome = mixed ? await ValidateMixedResponse(response, path, sequence, abort.Token).ConfigureAwait(false)
                : response.StatusCode != HttpStatusCode.OK ? "http-error"
                : string.Equals(await response.Content.ReadAsStringAsync(abort.Token).ConfigureAwait(false), JsonBody(path), StringComparison.Ordinal)
                    ? "ok" : "wrong-body";
        }
        catch (OperationCanceledException) { samples[sequence].Outcome = "timeout-or-canceled"; }
        catch (HttpRequestException error) { samples[sequence].Outcome = "transport-" + error.HttpRequestError; }
        catch (InvalidDataException) { samples[sequence].Outcome = "invalid-fixture-encoding"; }
        finally
        {
            Volatile.Write(ref samples[sequence].Completed, Stopwatch.GetTimestamp());
            Interlocked.Decrement(ref outstanding);
        }
    }
}

static async Task SampleProcesses(string path, string exitMarker, string[] identities)
{
    var processes = new List<(string Role, Process Process, long LastTicks, double LastCpu)>(identities.Length);
    foreach (var identity in identities)
    {
        var separator = identity.IndexOf(':');
        var role = identity[..separator];
        try
        {
            var target = identity[(separator + 1)..];
            var process = target == "self" ? Process.GetCurrentProcess() : Identity.Open(target);
            processes.Add((role, process, 0, 0));
        }
        catch (Exception error) when (role == "external-counters" && error is
            (ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception))
        {
            Console.Error.WriteLine($"Optional collector could not be sampled: {error.Message}");
        }
    }
    try
    {
        using var writer = new StreamWriter(path) { AutoFlush = true };
        writer.WriteLine("role,pid,utc,ticks,frequency,cpuTotalMilliseconds,cpuIntervalStartTicks,cpuPercentOfOneCore,workingSetBytes,privateBytes,threads,handles,processStartUtc");
        do
        {
            for (var i = 0; i < processes.Count; i++)
            {
                var state = processes[i];
                var process = state.Process;
                try
                {
                    process.Refresh();
                    if (process.HasExited) continue;
                    var cpu = process.TotalProcessorTime.TotalMilliseconds;
                    var ticks = Stopwatch.GetTimestamp();
                    var utc = DateTimeOffset.UtcNow;
                    var percent = state.LastTicks == 0 ? "" : ((cpu - state.LastCpu) * Stopwatch.Frequency / ((ticks - state.LastTicks) * 10d)).ToString("F4");
                    writer.WriteLine($"{state.Role},{process.Id},{utc:O},{ticks},{Stopwatch.Frequency},{cpu:F4},{Cell(state.LastTicks)},{percent},{process.WorkingSet64},{process.PrivateMemorySize64},{process.Threads.Count},{process.HandleCount},{Identity.StartUtc(process):O}");
                    state.LastTicks = ticks;
                    state.LastCpu = cpu;
                    processes[i] = state;
                }
                catch (InvalidOperationException) when (process.HasExited) { }
                catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
            }
            if (File.Exists(exitMarker)) break;
            await Task.Delay(1000);
        } while (true);
    }
    finally
    {
        foreach (var state in processes) state.Process.Dispose();
    }
}

static async Task<int> WatchRun(string directory, string runId, string abortName, int port,
    string appIdentity, string runnerIdentity, string originIdentity)
{
    using var abort = EventWaitHandle.OpenExisting(abortName);
    using var log = new StreamWriter(Path.Combine(directory, "watchdog.jsonl")) { AutoFlush = true };
    using var lifetime = new CancellationTokenSource();
    var readyPath = Path.Combine(directory, "watch-ready.json");
    var armPath = Path.Combine(directory, "watch-lab-arm");
    var completePath = Path.Combine(directory, "watch-lab-complete");
    var stopPath = Path.Combine(directory, "watch-stop");
    LabWatch? lab = null;
    var labReady = false;
    var labComplete = false;
    try
    {
        using var app = Identity.Open(appIdentity);
        using var runner = Identity.Open(runnerIdentity);
        using var origin = Identity.Open(originIdentity);
        var appExit = app.WaitForExitAsync(lifetime.Token);
        var runnerExit = runner.WaitForExitAsync(lifetime.Token);
        var originExit = origin.WaitForExitAsync(lifetime.Token);
        var ownedExit = Task.WhenAny(appExit, runnerExit, originExit);
        using var self = Process.GetCurrentProcess();
        var evidence = new { runId, app = Identity.Of(app), runner = Identity.Of(runner), origin = Identity.Of(origin), watchdog = Identity.Of(self), port };
        Record("WatchStarted", evidence);
        WriteJson(readyPath, evidence);
        while (true)
        {
            if (app.HasExited || runner.HasExited || origin.HasExited)
            {
                var (role, process) = app.HasExited ? ("app", app) : runner.HasExited ? ("runner", runner) : ("origin", origin);
                Record("OwnedProcessExit", new
                {
                    role, process = Identity.Of(process), exitCode = process.ExitCode, exitUtc = process.ExitTime.ToUniversalTime()
                });
                abort.Set();
                return 3;
            }
            if (ownedExit.IsCompleted)
            {
                await (await ownedExit.ConfigureAwait(false)).ConfigureAwait(false);
                continue; // Catch an exit that raced the liveness checks above on the next pass.
            }
            if (File.Exists(stopPath))
            {
                Record("WatchStopped", new { labComplete });
                return 0;
            }
            if (!labComplete && File.Exists(armPath))
            {
                lab ??= new LabWatch(Path.Combine(directory, "app-lifecycle.jsonl"), runId, app, port);
                var report = lab.Check();
                if (report is not null)
                {
                    Record(labReady ? "LabHeartbeatVerified" : "LabWatchReady", report);
                    if (!labReady) WriteJson(Path.Combine(directory, "lab-watch-ready.json"), report);
                    labReady = true;
                }
                if (File.Exists(completePath))
                {
                    var final = lab.Complete();
                    Record("LabWatchCompleted", final);
                    WriteJson(Path.Combine(directory, "lab-watch.json"), final);
                    labComplete = true;
                }
            }
            await Task.WhenAny(ownedExit, Task.Delay(1000)).ConfigureAwait(false);
        }
    }
    catch (Exception error)
    {
        try { Record("WatchdogFailed", new { error = error.GetType().Name, error.Message }); }
        finally { abort.Set(); }
        Console.Error.WriteLine(error);
        return 3;
    }
    finally
    {
        lifetime.Cancel();
        lab?.Dispose();
    }

    void Record(string eventName, object detail) => log.WriteLine(JsonSerializer.Serialize(new
    {
        @event = eventName, runId, utc = DateTimeOffset.UtcNow, ticks = Stopwatch.GetTimestamp(), detail
    }, JsonOptions.Compact));
}

static object? Percentiles(IEnumerable<double> values)
{
    var sorted = values.Order().ToArray();
    if (sorted.Length == 0) return null;
    double Pick(double percentile) => sorted[(int)Math.Ceiling(percentile * sorted.Length) - 1];
    return new { count = sorted.Length, p50 = Pick(.50), p95 = Pick(.95), p99 = Pick(.99), max = sorted[^1] };
}

static string Cell(long number) => number == 0 ? "" : number.ToString(CultureInfo.InvariantCulture);
static string JsonBody(string path) => "{\"path\":\"" + path + "\",\"kind\":\"proxyguy-local-benchmark\"}";
static void WriteJson<T>(string path, T value)
{
    var temporary = path + ".tmp";
    File.WriteAllText(temporary, JsonSerializer.Serialize(value, JsonOptions.Default));
    File.Move(temporary, path);
}

sealed record Origin(string[] Urls, int Pid, DateTime ProcessStartUtc);

static class JsonOptions
{
    public static readonly JsonSerializerOptions Default = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    public static readonly JsonSerializerOptions Compact = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
}

static class Identity
{
    public static DateTime StartUtc(Process process) => process.StartTime.ToUniversalTime();
    public static object Of(Process process) => new { pid = process.Id, processStartUtc = StartUtc(process) };

    public static Process Open(string identity)
    {
        var separator = identity.IndexOf(':');
        var process = Process.GetProcessById(int.Parse(identity.AsSpan(0, separator)));
        try
        {
            // Open and hold a handle before validating start time; a reused PID is never accepted.
            _ = process.SafeHandle;
            if (StartUtc(process).Ticks != long.Parse(identity.AsSpan(separator + 1)) || process.HasExited)
                throw new InvalidOperationException($"Original process {identity} is not alive.");
            return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }
}

sealed class RunAbort : IDisposable
{
    private readonly EventWaitHandle _signal;
    private readonly ProcessSignal _app;
    private readonly ProcessSignal _runner;
    private readonly RegisteredWaitHandle _signalWait, _appWait, _runnerWait;
    private readonly CancellationTokenSource _cancellation = new();
    private string? _reason;

    public RunAbort(string name, Process app, Process runner)
    {
        _signal = EventWaitHandle.OpenExisting(name);
        _app = new ProcessSignal(app);
        _runner = new ProcessSignal(runner);
        _appWait = Observe(_app, "app-exited");
        _runnerWait = Observe(_runner, "runner-exited");
        _signalWait = Observe(_signal, "run-stop-signaled");
        if (_app.WaitOne(0)) Stop("app-exited");
        else if (_runner.WaitOne(0)) Stop("runner-exited");
        else if (_signal.WaitOne(0)) Stop("run-stop-signaled");
    }

    public CancellationToken Token => _cancellation.Token;
    public string? Reason => Volatile.Read(ref _reason);

    private RegisteredWaitHandle Observe(WaitHandle handle, string reason) =>
        ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => Stop(reason), null, Timeout.Infinite, true);

    private void Stop(string reason)
    {
        if (Interlocked.CompareExchange(ref _reason, reason, null) is null) _cancellation.Cancel();
    }

    public void Dispose()
    {
        _appWait.Unregister(null);
        _runnerWait.Unregister(null);
        _signalWait.Unregister(null);
        _app.Dispose();
        _runner.Dispose();
        _signal.Dispose();
        // Registered callbacks can still be unwinding; the CTS owns no native handle.
    }

    private sealed class ProcessSignal : WaitHandle
    {
        public ProcessSignal(Process process) =>
            SafeWaitHandle = new SafeWaitHandle(process.SafeHandle.DangerousGetHandle(), ownsHandle: false);
    }
}

sealed class LabWatch(string lifecyclePath, string runId, Process app, int port) : IDisposable
{
    private static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(20);
    private readonly long _armedTicks = Stopwatch.GetTimestamp();
    private readonly DateTime _appStartUtc = Identity.StartUtc(app);
    private readonly ListenerTable _table = new();
    private readonly StringBuilder _line = new();
    private StreamReader? _journal;
    private Guid? _listenerId;
    private DateTimeOffset _latestHeartbeatUtc;
    private long _latestSeq, _heartbeatSeq, _firstCheckTicks, _lastCheckTicks, _lastHeartbeatTicks;
    private int _listenerChecks;
    private double _maxHeartbeatGapMs, _maxListenerCheckGapMs;

    public int Observations { get; private set; }

    public object? Check()
    {
        var ticks = Stopwatch.GetTimestamp();
        if (_lastCheckTicks != 0)
        {
            var gap = Stopwatch.GetElapsedTime(_lastCheckTicks, ticks);
            if (gap > MaxGap) throw new InvalidOperationException($"Watchdog listener checks stalled for {gap.TotalSeconds:F1}s.");
            _maxListenerCheckGapMs = Math.Max(_maxListenerCheckGapMs, gap.TotalMilliseconds);
        }
        _lastCheckTicks = ticks;
        var owners = _table.LoopbackOwners(port);
        if (owners.Count != 1 || owners[0] != app.Id)
            throw new InvalidOperationException($"127.0.0.1:{port} listener owner was [{string.Join(", ", owners)}], expected {app.Id}.");
        _listenerChecks++;

        if (_journal is null && File.Exists(lifecyclePath))
            _journal = new StreamReader(File.Open(lifecyclePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        var previousCount = Observations;
        if (_journal is not null)
        {
            for (int ch; (ch = _journal.Read()) >= 0;)
            {
                if (ch != '\n') { _line.Append((char)ch); continue; }
                using var record = JsonDocument.Parse(_line.ToString());
                _line.Clear();
                Accept(record.RootElement);
            }
        }
        if (Stopwatch.GetElapsedTime(_lastHeartbeatTicks == 0 ? _armedTicks : _lastHeartbeatTicks) > MaxGap)
            throw new InvalidOperationException("No matching lab heartbeat within 20 seconds.");
        return Observations != previousCount ? Report() : null;
    }

    private void Accept(JsonElement record)
    {
        var sequence = record.GetProperty("seq").GetInt64();
        if (sequence <= _latestSeq) throw new InvalidOperationException("Lifecycle sequence is not strictly increasing.");
        _latestSeq = sequence;
        var eventName = record.GetProperty("event").GetString();
        if (_listenerId is not null && eventName is ("ListenerStarted" or "ListenerStopped"))
            throw new InvalidOperationException($"Unexpected {eventName} during verified lab traffic.");
        if (eventName != "Heartbeat") return;
        if (record.GetProperty("runId").GetString() != runId || record.GetProperty("pid").GetInt32() != app.Id ||
            record.GetProperty("processStartUtc").GetDateTimeOffset().UtcDateTime != _appStartUtc)
            throw new InvalidOperationException("Lifecycle heartbeat identity does not match the original app.");
        var utc = record.GetProperty("utc").GetDateTimeOffset();
        var listenerId = record.GetProperty("listenerId");
        var listenerPort = record.GetProperty("listenerPort");
        var ticks = record.GetProperty("monotonicTicks").GetInt64();
        if (record.GetProperty("monotonicFrequency").GetInt64() != Stopwatch.Frequency || ticks > Stopwatch.GetTimestamp())
            throw new InvalidOperationException("Lifecycle heartbeat did not use the shared monotonic clock.");
        if (ticks < _armedTicks) return;
        if (!record.GetProperty("listenerRunning").GetBoolean() ||
            listenerId.ValueKind != JsonValueKind.String || !listenerId.TryGetGuid(out var id) || id == Guid.Empty ||
            listenerPort.ValueKind != JsonValueKind.Number || listenerPort.GetInt32() != port ||
            (_listenerId is not null && _listenerId != id))
            throw new InvalidOperationException("Lifecycle heartbeat listener identity changed or did not match the proxy port.");
        if (_listenerId is null)
        {
            _listenerId = id;
            _firstCheckTicks = _lastCheckTicks;
        }
        else
        {
            var gap = Stopwatch.GetElapsedTime(_lastHeartbeatTicks, ticks);
            if (gap <= TimeSpan.Zero || gap > MaxGap)
                throw new InvalidOperationException($"Lifecycle heartbeat sequence has an invalid {gap.TotalSeconds:F1}s monotonic gap.");
            _maxHeartbeatGapMs = Math.Max(_maxHeartbeatGapMs, gap.TotalMilliseconds);
        }
        _latestHeartbeatUtc = utc;
        _heartbeatSeq = sequence;
        _lastHeartbeatTicks = ticks;
        Observations++;
    }

    public object Complete()
    {
        if (Observations < 2) throw new InvalidOperationException("Fewer than two matching lab heartbeats were observed.");
        return Report();
    }

    private object Report() => new
    {
        runId, appPid = app.Id, appProcessStartUtc = _appStartUtc, listenerId = _listenerId, port,
        firstCheckTicks = _firstCheckTicks, lastCheckTicks = _lastCheckTicks, listenerChecks = _listenerChecks,
        heartbeatObservations = Observations, latestHeartbeatSeq = _heartbeatSeq, latestHeartbeatUtc = _latestHeartbeatUtc,
        maxHeartbeatGapMs = _maxHeartbeatGapMs, maxListenerCheckGapMs = _maxListenerCheckGapMs
    };

    public void Dispose()
    {
        _journal?.Dispose();
        _table.Dispose();
    }
}

sealed class ListenerTable : IDisposable
{
    private IntPtr _buffer;
    private int _size;
    private readonly List<int> _owners = [];

    public List<int> LoopbackOwners(int port)
    {
        while (true)
        {
            var needed = _size;
            var error = GetExtendedTcpTable(_buffer, ref needed, false, 2, 3, 0);
            if (error == 0) break;
            if (error != 122) throw new System.ComponentModel.Win32Exception((int)error);
            _size = needed;
            _buffer = _buffer == IntPtr.Zero ? Marshal.AllocHGlobal(_size) : Marshal.ReAllocHGlobal(_buffer, (IntPtr)_size);
        }
        _owners.Clear();
        var count = Marshal.ReadInt32(_buffer);
        for (var row = 0; row < count; row++)
        {
            const int rowSize = 6 * sizeof(int);
            var offset = sizeof(int) + row * rowSize;
            var localAddress = Marshal.ReadInt32(_buffer, offset + sizeof(int));
            var localPort = (ushort)Marshal.ReadInt32(_buffer, offset + 2 * sizeof(int));
            if (localAddress == 0x0100007f && (ushort)IPAddress.NetworkToHostOrder((short)localPort) == port)
                _owners.Add(Marshal.ReadInt32(_buffer, offset + 5 * sizeof(int)));
        }
        return _owners;
    }

    public void Dispose() => Marshal.FreeHGlobal(_buffer);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool sorted,
        uint addressFamily, int tableClass, uint reserved);
}

struct RequestSample
{
    public long Scheduled, Start, Completed;
    public int Status;
    public string? Outcome;
}

sealed class ExplicitProxy(Uri endpoint) : IWebProxy
{
    public ICredentials? Credentials { get; set; }
    public Uri GetProxy(Uri destination) => endpoint;
    public bool IsBypassed(Uri host) => false;
}

// Normal Thread.Sleep can round a 1 ms interval up to a Windows scheduler quantum.
sealed class PacingTimer : IDisposable
{
    private readonly SafeWaitHandle? _timer = OperatingSystem.IsWindows() ? CreateWaitableTimerEx(IntPtr.Zero, null, 2, 0x100002) : null;
    public bool HighResolution => _timer is { IsInvalid: false };

    public void WaitUntil(long deadline, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var remaining = (deadline - Stopwatch.GetTimestamp()) * 1000d / Stopwatch.Frequency;
            if (remaining <= 0) return;
            if (remaining > 0.075 && _timer is { IsInvalid: false })
            {
                var dueTime = -(long)(Math.Min(remaining, 50) * 10_000);
                if (SetWaitableTimer(_timer, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false) &&
                    WaitForSingleObject(_timer, uint.MaxValue) == 0)
                    continue;
            }
            if (remaining > 2) Thread.Sleep(1);
            else Thread.SpinWait(24);
        }
    }

    public void Dispose() => _timer?.Dispose();
    [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", CharSet = CharSet.Unicode)]
    private static extern SafeWaitHandle CreateWaitableTimerEx(IntPtr attributes, string? name, uint flags, uint access);
    [DllImport("kernel32.dll")]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long dueTime, int period, IntPtr callback, IntPtr context, bool resume);
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);
}
