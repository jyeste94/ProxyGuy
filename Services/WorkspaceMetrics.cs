using System.Diagnostics;
using System.Text.Json;

namespace ProxyGuy.Services;

internal enum WorkspaceMeasure
{
    CaptureToUi, Dispatch, Batch, Filter, DomainSelection, RequestSelection, Inspector,
    FilterDebounce, FilterSchedule, FilterCompile, FilterCandidates, FilterEvaluate, FilterProjection, FilterOrder, FilterApply,
    LayoutCallback, CompositionCallback, RowCreate, RowRebind,
    DirtyRows, RealizedRows, RowModels, RowModelsCreated
}

// Enabled only in validation builds. No traffic metadata is logged, and the UI never writes the file.
internal sealed class WorkspaceMetrics : IAsyncDisposable
{
    private const int MaxSamples = 8192;
    private static readonly string[] Names =
    [
        "captureToUi", "dispatch", "batch", "filter", "domainSelection", "requestSelection", "inspector",
        "filterDebounce", "filterSchedule", "filterCompile", "filterCandidates", "filterEvaluate", "filterProjection", "filterOrder", "filterApply",
        "layoutCallback", "compositionCallback", "rowCreate", "rowRebind",
        "dirtyRows", "realizedRows", "rowModels", "rowModelsCreated"
    ];
    private readonly Samples[] _samples = Names.Select(_ => new Samples()).ToArray();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _writer;
    internal ViewportJournal? Viewport { get; } = ViewportJournal.TryCreate();
    private long _diskBytes;
    private int _retained;
    private long _coalesced;

    private WorkspaceMetrics(string path) => _writer = Task.Run(() => WriteAsync(path));

    internal static WorkspaceMetrics? TryCreate()
    {
        if (!AppProfile.IsIsolated) return null;
        var path = Environment.GetEnvironmentVariable("PROXYGUY_METRICS_PATH");
        return path is not null && Path.IsPathFullyQualified(path) ? new(path) : null;
    }

    internal void Elapsed(WorkspaceMeasure key, long timestamp) => Record(key, Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds);
    internal void Record(WorkspaceMeasure key, double value)
    {
        if (!double.IsFinite(value) || value < 0) return;
        var samples = _samples[(int)key];
        lock (samples)
        {
            samples.Values[samples.Written % MaxSamples] = value;
            samples.Written++;
        }
    }

    internal void SetSession(int retained, long coalesced, long diskBytes)
    {
        Volatile.Write(ref _retained, retained);
        Volatile.Write(ref _coalesced, coalesced);
        Volatile.Write(ref _diskBytes, diskBytes);
    }

    private async Task WriteAsync(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var stream = new StreamWriter(path, append: false);
            using var process = Process.GetCurrentProcess();
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            var lastUtc = DateTime.UtcNow;
            var previous = Stopwatch.GetTimestamp();
            var lastCpu = process.TotalProcessorTime.TotalMilliseconds;
            var lastAllocated = GC.GetTotalAllocatedBytes();
            var scratch = new double[MaxSamples];
            while (true)
            {
                try { if (!await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false)) break; }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
                var utc = DateTime.UtcNow;
                var elapsed = Stopwatch.GetElapsedTime(previous).TotalSeconds;
                previous = Stopwatch.GetTimestamp();
                for (var i = 0; i < _samples.Length; i++)
                {
                    var samples = _samples[i];
                    int total, count;
                    lock (samples)
                    {
                        total = samples.Written;
                        count = Math.Min(MaxSamples, total);
                        samples.Values.AsSpan(0, count).CopyTo(scratch);
                        samples.Written = 0;
                    }
                    if (count == 0) continue;
                    Array.Sort(scratch, 0, count);
                    await stream.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        kind = Names[i], utc, fromUtc = lastUtc, count, overwritten = total - count,
                        unit = i >= (int)WorkspaceMeasure.DirtyRows ? "rows" : "ms",
                        p50 = Percentile(scratch, count, .50), p95 = Percentile(scratch, count, .95), p99 = Percentile(scratch, count, .99),
                        max = scratch[count - 1]
                    })).ConfigureAwait(false);
                }
                process.Refresh();
                var cpu = process.TotalProcessorTime.TotalMilliseconds;
                var allocated = GC.GetTotalAllocatedBytes();
                await stream.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    kind = "counters", utc, fromUtc = lastUtc, seconds = elapsed,
                    cpuPercentOfMachine = (cpu - lastCpu) / (Math.Max(elapsed, .001) * 10 * Environment.ProcessorCount),
                    workingSetBytes = process.WorkingSet64, managedBytes = GC.GetTotalMemory(false),
                    privateBytes = process.PrivateMemorySize64, totalAllocatedBytes = allocated,
                    committedAfterGcBytes = GC.GetGCMemoryInfo().TotalCommittedBytes,
                    heapAfterGcBytes = GC.GetGCMemoryInfo().HeapSizeBytes,
                    allocationBytesPerSecond = (allocated - lastAllocated) / Math.Max(elapsed, .001),
                    gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2),
                    bodyDiskBytes = Volatile.Read(ref _diskBytes), retained = Volatile.Read(ref _retained), coalesced = Volatile.Read(ref _coalesced)
                })).ConfigureAwait(false);
                lastCpu = cpu;
                lastAllocated = allocated;
                lastUtc = utc;
                await stream.FlushAsync().ConfigureAwait(false);
                if (_stop.IsCancellationRequested) break;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            CrashLogger.Log("Workspace measurement", error);
        }
    }

    private static double Percentile(double[] sorted, int count, double percent) => sorted[(int)Math.Ceiling(count * percent) - 1];

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { await _writer.ConfigureAwait(false); }
        finally
        {
            _stop.Dispose();
            if (Viewport is { } viewport) await viewport.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class Samples
    {
        internal readonly double[] Values = new double[MaxSamples];
        internal int Written;
    }
}
