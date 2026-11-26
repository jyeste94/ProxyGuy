using ProxyGuy.Models;

namespace ProxyGuy.Services;

internal readonly record struct DomainStatistics(string Authority, int Total, int Active, int Errors, DateTime LastActivity);
internal sealed record TrafficChanges(long Generation, bool Reset, RequestInfo[] Changed, long[] Removed,
    DomainStatistics[] Domains, int Retained, int Active, int DomainCount, long Evicted, long Coalesced);

// Network callbacks own ingress. The single presentation consumer drains bounded change sets;
// it can resync from authoritative state without blocking capture on a dispatcher or losing requests.
public sealed class TrafficSession
{
    internal const int DefaultCapacity = 10_000;
    private const int MaxDirty = 8_192;
    private readonly object _gate = new();
    private readonly Helpers.BodyStorage _bodies;
    private readonly Dictionary<long, Entry> _entries = [];
    private readonly Dictionary<string, HashSet<long>> _authorityIds = new(StringComparer.Ordinal);
    private readonly LinkedList<long> _evictable = [];
    private readonly Dictionary<string, DomainStatistics> _domains = new(StringComparer.Ordinal);
    private readonly HashSet<long> _changed = [];
    private readonly HashSet<long> _removed = [];
    private readonly HashSet<string> _dirtyDomains = new(StringComparer.Ordinal);
    private long _sequence;
    private long _generation = 1;
    private bool _reset = true;
    private bool _recording = true;
    private int _active;
    private int _pinned;
    private long _evicted;
    private long _coalesced;
    private long _estimatedBytes;
    private int _capacity = DefaultCapacity;
    private TimeSpan? _maxAge;

    public TrafficSession(Helpers.BodyStorage bodies) => _bodies = bodies;
    private long _memoryBudget = 128L * 1024 * 1024;

    private sealed class Entry(RequestInfo info, LinkedListNode<long>? node, long estimatedBytes)
    {
        public RequestInfo Info = info;
        public LinkedListNode<long>? Node = node;
        public long EstimatedBytes = estimatedBytes;
        public CancellationTokenSource? CaptureLifetime;
    }

    internal bool Recording { get { lock (_gate) return _recording; } set { lock (_gate) _recording = value; } }
    internal long Generation => Volatile.Read(ref _generation);

    internal long AllocateSequence() => Interlocked.Increment(ref _sequence);

    internal CancellationToken CaptureLifetime(long generation, long sequence)
    {
        lock (_gate)
        {
            return generation == _generation && _entries.TryGetValue(sequence, out var entry) && entry.Info.IsActive
                ? (entry.CaptureLifetime ??= new()).Token : new CancellationToken(canceled: true);
        }
    }

    // Cancel marks the token immediately, but recycling a staged body never runs under the session lock.
    private static async Task CancelCaptureAsync(CancellationTokenSource source)
    {
        await source.CancelAsync().ConfigureAwait(false);
        source.Dispose();
    }

    // Imported records have globally allocated IDs and independent body references.
    internal int Replace(IReadOnlyList<RequestInfo> records, CancellationToken stop = default)
    {
        lock (_gate)
        {
            stop.ThrowIfCancellationRequested();
            Clear();
            foreach (var record in records)
            {
                Publish(record with { Generation = _generation, Revision = 0, IsPinned = false });
                if (record.IsPinned) TogglePin(record.Sequence);
            }
            return _entries.Count;
        }
    }

    internal RequestInfo? LatestInAuthority(string authority)
    {
        lock (_gate)
        {
            if (!_authorityIds.TryGetValue(authority, out var ids)) return null;
            RequestInfo? latest = null;
            foreach (var id in ids)
                if (latest == null || id > latest.Sequence) latest = _entries[id].Info;
            return latest;
        }
    }

    internal long? BeginCapture()
    {
        lock (_gate) return _recording ? _generation : null;
    }

    internal void Configure(int capacity, TimeSpan? maxAge, long memoryBudget)
    {
        lock (_gate)
        {
            _capacity = Math.Clamp(capacity, 1, 100_000);
            _maxAge = maxAge;
            _memoryBudget = memoryBudget;
            Trim(DateTime.UtcNow);
        }
    }

    internal bool Publish(RequestInfo info, CancellationToken stop = default)
    {
        lock (_gate)
        {
            if (info.Generation != _generation || stop.IsCancellationRequested) return false;

            if (_entries.TryGetValue(info.Sequence, out var entry))
            {
                var previous = entry.Info;
                if (!previous.IsActive || info.Revision <= previous.Revision) return false;
                info = info with { IsPinned = previous.IsPinned };
                entry.Info = info;
                var updatedBytes = Estimate(info);
                _estimatedBytes += updatedBytes - entry.EstimatedBytes;
                entry.EstimatedBytes = updatedBytes;
                ChangeDomain(info, previous);
                if (!info.IsActive && entry.CaptureLifetime is { } source)
                {
                    entry.CaptureLifetime = null;
                    _ = CancelCaptureAsync(source);
                }
            }
            else
            {
                if (info.Revision != 0) return false;
                var estimatedBytes = Estimate(info);
                _estimatedBytes += estimatedBytes;
                _entries.Add(info.Sequence, new(info, _evictable.AddLast(info.Sequence), estimatedBytes));
                ChangeDomain(info, null);
                if (!_authorityIds.TryGetValue(info.Domain, out var ids))
                    _authorityIds.Add(info.Domain, ids = []);
                ids.Add(info.Sequence);
            }

            if (!_reset && !_changed.Add(info.Sequence)) _coalesced++;
            Trim(DateTime.UtcNow);
            CheckChangeBudget();
            return true;
        }
    }

    internal bool TryGet(long id, out RequestInfo info)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(id, out var entry))
            {
                info = entry.Info;
                return true;
            }
            info = null!;
            return false;
        }
    }

    internal RequestInfo[] Snapshot()
    {
        lock (_gate) return _entries.Values.Select(entry => entry.Info).ToArray();
    }

    internal bool TogglePin(long id)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var entry)) return false;
            if (entry.Node is { } node)
            {
                // Pins never consume the entire history and remain subject to the memory safety limit.
                if (_pinned >= Math.Min(1_000, _capacity / 4) || _estimatedBytes >= _memoryBudget) return false;
                _evictable.Remove(node);
                entry.Node = null;
                _pinned++;
            }
            else
            {
                entry.Node = _evictable.AddFirst(id);
                _pinned--;
            }
            entry.Info = entry.Info with { IsPinned = entry.Node is null };
            if (!_reset) _changed.Add(id);
            CheckChangeBudget();
            return true;
        }
    }

    internal void Remove(IEnumerable<long> ids)
    {
        lock (_gate)
        {
            foreach (var id in ids) RemoveCore(id);
            CheckChangeBudget();
        }
    }

    internal void CancelActive()
    {
        lock (_gate)
        {
            foreach (var entry in _entries.Values)
            {
                if (!entry.Info.IsActive) continue;
                var previous = entry.Info;
                var info = previous with
                {
                    Revision = previous.Revision + 1, Status = "Cancelled", IsActive = false,
                    RequestPayload = previous.RequestPayload.State == BodyState.Loading
                        ? previous.RequestPayload with { State = BodyState.ReadError } : previous.RequestPayload,
                    ResponsePayload = previous.ResponsePayload.State == BodyState.Loading
                        ? previous.ResponsePayload with { State = BodyState.ReadError } : previous.ResponsePayload
                };
                if (entry.CaptureLifetime is { } source)
                {
                    entry.CaptureLifetime = null;
                    _ = CancelCaptureAsync(source);
                }
                entry.Info = info;
                ChangeDomain(info, previous);
                if (!_reset) _changed.Add(info.Sequence);
            }
            CheckChangeBudget();
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            Interlocked.Increment(ref _generation);
            foreach (var entry in _entries.Values)
            {
                if (entry.CaptureLifetime is { } source) _ = CancelCaptureAsync(source);
                ReleaseBodies(entry.Info);
            }
            _entries.Clear();
            _evictable.Clear();
            _domains.Clear();
            _authorityIds.Clear();
            _pinned = _active = 0;
            _evicted = _coalesced = _estimatedBytes = 0;
            MarkReset();
        }
    }

    internal TrafficChanges? TakeChanges(bool reset = false, string? authority = null)
    {
        lock (_gate)
        {
            if (_maxAge.HasValue) Trim(DateTime.UtcNow);
            if (reset) MarkReset();
            if (!_reset && _changed.Count == 0 && _removed.Count == 0) return null;

            RequestInfo[] requests;
            if (!_reset) requests = _changed.Select(id => _entries[id].Info).ToArray();
            else if (authority == null) requests = _entries.Values.Select(entry => entry.Info).ToArray();
            else requests = _authorityIds.TryGetValue(authority, out var ids)
                ? ids.Select(id => _entries[id].Info).ToArray() : [];
            var domains = _reset ? _domains.Values.ToArray() : _dirtyDomains.Select(key =>
                _domains.TryGetValue(key, out var stats) ? stats : new DomainStatistics(key, 0, 0, 0, default)).ToArray();
            var result = new TrafficChanges(_generation, _reset, requests, _removed.ToArray(), domains,
                _entries.Count, _active, _domains.Count, _evicted, _coalesced);
            _reset = false;
            _changed.Clear();
            _removed.Clear();
            _dirtyDomains.Clear();
            return result;
        }
    }

    private void ChangeDomain(RequestInfo? current, RequestInfo? previous)
    {
        var key = (current ?? previous!).Domain;
        _domains.TryGetValue(key, out var stats);
        var activeDelta = (current?.IsActive == true ? 1 : 0) - (previous?.IsActive == true ? 1 : 0);
        var errorDelta = (current?.IsError == true ? 1 : 0) - (previous?.IsError == true ? 1 : 0);
        var count = stats.Total + (current is null ? -1 : previous is null ? 1 : 0);
        _active += activeDelta;
        if (count == 0) _domains.Remove(key);
        else
        {
            var activity = current?.CompletedAt ?? current?.ResponseStartedAt ?? current?.Time ?? stats.LastActivity;
            _domains[key] = new(key, count, stats.Active + activeDelta, stats.Errors + errorDelta,
                activity > stats.LastActivity ? activity : stats.LastActivity);
        }
        if (!_reset) _dirtyDomains.Add(key);
    }

    private void Trim(DateTime utcNow)
    {
        while (_evictable.First is { } first)
        {
            if (_entries.Count <= _capacity && _estimatedBytes <= _memoryBudget &&
                (!_maxAge.HasValue || _entries[first.Value].Info.Time >= utcNow - _maxAge.Value)) break;
            RemoveCore(first.Value);
            _evicted++;
        }
        while (_entries.Count > _capacity || _estimatedBytes > _memoryBudget)
        {
            RemoveCore(_entries.First().Key);
            _evicted++;
        }
    }

    private void RemoveCore(long id)
    {
        if (!_entries.Remove(id, out var entry)) return;
        if (entry.CaptureLifetime is { } source) _ = CancelCaptureAsync(source);
        if (entry.Node is { } node) _evictable.Remove(node);
        else _pinned--;
        _estimatedBytes -= entry.EstimatedBytes;
        ChangeDomain(null, entry.Info);
        var ids = _authorityIds[entry.Info.Domain];
        ids.Remove(id);
        if (ids.Count == 0) _authorityIds.Remove(entry.Info.Domain);
        if (!_reset)
        {
            _changed.Remove(id);
            _removed.Add(id);
        }
        ReleaseBodies(entry.Info);
    }

    private void CheckChangeBudget()
    {
        if (_changed.Count + _removed.Count > MaxDirty) MarkReset();
    }

    private void MarkReset()
    {
        _reset = true;
        _changed.Clear();
        _removed.Clear();
        _dirtyDomains.Clear();
    }

    private static long Estimate(RequestInfo info)
    {
        long bytes = 512L + 2L * (info.Url.Length + info.Method.Length + info.Domain.Length + info.Authority.Path.Length);
        foreach (var header in info.RequestHeaders) bytes += 64L + 2L * (header.Key.Length + header.Value.Length);
        foreach (var header in info.ResponseHeaders) bytes += 64L + 2L * (header.Key.Length + header.Value.Length);
        return bytes + (info.RequestPayload.InlineBytes?.Length ?? 0) + (info.ResponsePayload.InlineBytes?.Length ?? 0);
    }

    // Never delete files under the capture state lock: BodyStorage schedules cleanup through its disk worker.
    private void ReleaseBodies(RequestInfo info)
    {
        _bodies.Release(info.RequestPayload);
        _bodies.Release(info.ResponsePayload);
    }
}
