using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
switch (args)
{
    case ["origin", var directory]:
        await RunOrigin(directory);
        break;
    case ["load", var output, var origin, var port, var scenario, var rate, var seconds]:
        await RunLoad(output, origin, int.Parse(port), scenario, int.Parse(rate), int.Parse(seconds));
        break;
    case ["sample", var log, var exitMarker, .. var processes] when processes.Length != 0:
        await SampleProcesses(log, exitMarker, processes);
        break;
    default:
        Console.Error.WriteLine("Commands: origin <directory> | load <directory> <originJson> <proxyPort> <scenario> <rate> <seconds> | sample <csv> <exitMarker> <role:pid>...");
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
    app.MapGet("/measure/{scenario}/{sequence:int}", (HttpContext context, string scenario) =>
    {
        arrivals.AddOrUpdate(scenario, 1, static (_, count) => count + 1);
        return Results.Text(JsonBody(context.Request.Path.Value!), "application/json");
    });
    app.MapGet("/__measure_counts/{scenario}", (string scenario) => arrivals.GetValueOrDefault(scenario));
    await app.StartAsync();
    WriteJson(Path.Combine(directory, "origin.json"), new Origin(app.Urls.Order().ToArray(), Environment.ProcessId));
    await app.WaitForShutdownAsync();
}

static async Task RunLoad(string directory, string originPath, int proxyPort, string scenario, int rate, int seconds)
{
    if (rate <= 0 || seconds <= 0 || !scenario.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
        throw new ArgumentException("A positive rate, duration and simple scenario name are required.");
    var origin = JsonSerializer.Deserialize<Origin>(File.ReadAllText(originPath), JsonOptions.Default)!;
    if (origin.Urls.Length != 2 || origin.Urls.Any(url => new Uri(url) is not { Scheme: "http", Host: "127.0.0.1" }))
        throw new ArgumentException("Both target authorities must be IPv4 loopback HTTP listeners.");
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
        pid = Environment.ProcessId, originPid = origin.Pid, origin.Urls, timer.HighResolution
    });

    for (var i = 0; i < planned; i++)
    {
        var scheduled = start + i * frequency / rate;
        samples[i].Scheduled = scheduled;
        timer.WaitUntil(scheduled);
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
    timer.WaitUntil(end);
    await Task.WhenAll(drain.OfType<Task>());
    var finished = Stopwatch.GetTimestamp();

    // Query the origin directly and after drain; the probe never passes through ProxyGuy.
    int? originArrivals = null;
    string? originProbeError = null;
    try
    {
        originArrivals = int.Parse(await direct.GetStringAsync($"{origin.Urls[0]}/__measure_counts/{scenario}"));
    }
    catch (Exception error) { originProbeError = error.GetType().Name + ": " + error.Message; }

    using (var csv = new StreamWriter(Path.Combine(directory, "requests.csv")))
    {
        csv.WriteLine("sequence,authorityIndex,scheduledTicks,startTicks,completedTicks,httpStatus,outcome");
        for (var i = 0; i < samples.Length; i++)
        {
            var sample = samples[i];
            csv.WriteLine($"{i},{i % origin.Urls.Length},{sample.Scheduled},{Cell(sample.Start)},{Cell(sample.Completed)},{Cell(sample.Status)},{sample.Outcome}");
        }
    }
    var starts = samples.Where(sample => sample.Start != 0).ToArray();
    var success = starts.Count(sample => sample.Outcome == "ok");
    var issuedInWindow = starts.Count(sample => sample.Start < end);
    var successInWindow = starts.Count(sample => sample.Outcome == "ok" && sample.Completed < end);
    var first = starts.Length == 0 ? (long?)null : starts.Min(sample => sample.Start);
    var last = starts.Length == 0 ? (long?)null : starts.Max(sample => sample.Start);
    var lastComplete = starts.Length == 0 ? (long?)null : starts.Max(sample => sample.Completed);
    WriteJson(Path.Combine(directory, "summary.json"), new
    {
        scenario, targetRequestsPerSecond = rate, requestedSeconds = seconds, planned, started = starts.Length,
        startedInWindow = issuedInWindow, startedPerWindowSecond = (double)issuedInWindow / seconds,
        validated = success, validatedBeforeEnd = successInWindow,
        validatedPerWindowSecond = (double)successInWindow / seconds, originArrivals, originProbeError,
        clientErrors = starts.Length - success, unsent = planned - starts.Length,
        byOutcome = samples.GroupBy(sample => sample.Outcome!).ToDictionary(group => group.Key, group => group.Count()),
        httpStatuses = starts.Where(sample => sample.Status != 0).GroupBy(sample => sample.Status).ToDictionary(g => g.Key, g => g.Count()),
        firstStartTicks = first, lastStartTicks = last, lastCompletionTicks = lastComplete, drainedTicks = finished,
        firstStartUtc = first is long f ? ToUtc(f) : (DateTimeOffset?)null,
        lastStartUtc = last is long l ? ToUtc(l) : (DateTimeOffset?)null,
        lastCompletionUtc = lastComplete is long c ? ToUtc(c) : (DateTimeOffset?)null,
        elapsedFirstToLastStartMs = first is long firstTick && last is long lastTick ? ToMs(lastTick - firstTick) : (double?)null,
        elapsedFirstToLastCompletionMs = first is long firstSent && lastComplete is long lastResponse ? ToMs(lastResponse - firstSent) : (double?)null,
        postWindowDrainMs = ToMs(finished - end), maxOutstanding,
        startLatenessMs = Percentiles(starts.Select(sample => ToMs(sample.Start - sample.Scheduled))),
        validatedRoundTripMs = Percentiles(starts.Where(sample => sample.Outcome == "ok").Select(sample => ToMs(sample.Completed - sample.Start)))
    });

    async Task Send(int sequence)
    {
        var path = $"/measure/{scenario}/{sequence}";
        var uri = origin.Urls[sequence % origin.Urls.Length] + path;
        samples[sequence].Start = Stopwatch.GetTimestamp();
        if (samples[sequence].Start >= end)
        {
            samples[sequence].Start = 0;
            samples[sequence].Outcome = "missed-window";
            Interlocked.Decrement(ref outstanding);
            return;
        }
        try
        {
            using var response = await client.GetAsync(uri).ConfigureAwait(false);
            samples[sequence].Status = (int)response.StatusCode;
            samples[sequence].Outcome = response.StatusCode != HttpStatusCode.OK ? "http-error" :
                string.Equals(await response.Content.ReadAsStringAsync().ConfigureAwait(false), JsonBody(path), StringComparison.Ordinal)
                    ? "ok" : "wrong-body";
        }
        catch (OperationCanceledException) { samples[sequence].Outcome = "timeout-or-canceled"; }
        catch (HttpRequestException error) { samples[sequence].Outcome = "transport-" + error.HttpRequestError; }
        finally
        {
            samples[sequence].Completed = Stopwatch.GetTimestamp();
            Interlocked.Decrement(ref outstanding);
        }
    }
}

static async Task SampleProcesses(string path, string exitMarker, string[] identities)
{
    var processes = new List<(string Role, Process Process, long LastTicks, double LastCpu)>(identities.Length);
    foreach (var identity in identities)
    {
        var split = identity.Split(':');
        try
        {
            var process = split[1] == "self" ? Process.GetCurrentProcess() : Process.GetProcessById(int.Parse(split[1]));
            processes.Add((split[0], process, 0, 0));
        }
        catch (ArgumentException) { Console.Error.WriteLine($"Unable to attach sampler to {identity}."); }
    }
    try
    {
        using var writer = new StreamWriter(path) { AutoFlush = true };
        writer.WriteLine("role,pid,utc,ticks,frequency,cpuTotalMilliseconds,cpuIntervalStartTicks,cpuPercentOfOneCore,workingSetBytes,privateBytes,threads,handles");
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
                    writer.WriteLine($"{state.Role},{process.Id},{utc:O},{ticks},{Stopwatch.Frequency},{cpu:F4},{Cell(state.LastTicks)},{percent},{process.WorkingSet64},{process.PrivateMemorySize64},{process.Threads.Count},{process.HandleCount}");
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

sealed record Origin(string[] Urls, int Pid);

static class JsonOptions
{
    public static readonly JsonSerializerOptions Default = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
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

    public void WaitUntil(long deadline)
    {
        while (true)
        {
            var remaining = (deadline - Stopwatch.GetTimestamp()) * 1000d / Stopwatch.Frequency;
            if (remaining <= 0) return;
            if (remaining > 0.075 && _timer is { IsInvalid: false })
            {
                var dueTime = -(long)(remaining * 10_000);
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
