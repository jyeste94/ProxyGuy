using ProxyGuy.Models;

namespace ProxyGuy.Services;

internal readonly record struct DomainStatistics(string Authority, int Total, int Active, int Errors, DateTime LastActivity);
internal sealed record TrafficChanges(long Generation, bool Reset, RequestInfo[] Changed, long[] Removed,
    DomainStatistics[] Domains, int Retained, int Active, int DomainCount, long Evicted, long Coalesced,
    long SnapshotVersion, long DomainVersion, bool ResetsDomains);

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
    private readonly UrlStructureIndex _structure = new();
    private static readonly string[] IndexedMethods = ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS", "CONNECT", "TRACE"];
    private readonly int[] _methodCounts = new int[IndexedMethods.Length];
    private readonly HashSet<long> _changed = [];
    private readonly HashSet<long> _removed = [];
    private readonly HashSet<string> _dirtyDomains = new(StringComparer.Ordinal);
    private long _sequence;
    private long _generation = 1;
    private long _snapshotVersion;
    private long _domainVersion;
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
    private long TotalEstimatedBytes => _estimatedBytes + _structure.EstimatedBytes;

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
                if (info.Domain == previous.Domain) ChangeDomain(info, previous);
                else
                {
                    ChangeDomain(null, previous);
                    RemoveAuthorityId(previous);
                    ChangeDomain(info, null);
                    AddAuthorityId(info);
                }
                if (!string.Equals(previous.Method, info.Method, StringComparison.OrdinalIgnoreCase))
                {
                    CountMethod(previous.Method, -1);
                    CountMethod(info.Method, 1);
                }
                _structure.Change(previous, info);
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
                AddAuthorityId(info);
                CountMethod(info.Method, 1);
                _structure.Change(null, info);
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
        lock (_gate) return ReadSnapshot(null);
    }

    internal RequestInfo[] SnapshotAuthority(string authority)
    {
        lock (_gate) return ReadSnapshot(authority);
    }

    internal RequestInfo[] SnapshotSelected(IReadOnlyList<long> selectedIds)
    {
        if (selectedIds.Count == 0) return [];
        lock (_gate)
        {
            var selected = new RequestInfo[selectedIds.Count];
            var count = 0;
            for (int i = 0; i < selectedIds.Count; i++)
                if (_entries.TryGetValue(selectedIds[i], out var entry)) selected[count++] = entry.Info;
            if (count != selected.Length) Array.Resize(ref selected, count);
            return selected;
        }
    }

    // Called under _gate; only copy the selected authority rather than the whole ledger.
    private RequestInfo[] ReadSnapshot(string? authority)
    {
        if (authority == null)
        {
            var all = new RequestInfo[_entries.Count];
            var index = 0;
            foreach (var entry in _entries.Values) all[index++] = entry.Info;
            return all;
        }
        if (!_authorityIds.TryGetValue(authority, out var ids)) return [];
        var matching = new RequestInfo[ids.Count];
        var position = 0;
        foreach (var id in ids) matching[position++] = _entries[id].Info;
        return matching;
    }

    internal long StructureVersion => _structure.Version;

    internal (long Version, UrlStructureNode[] Nodes)? ReadStructure(
        UrlScope? scope, long knownVersion, CancellationToken stop = default)
    {
        UrlStructureIndex.Level? level;
        lock (_gate) level = _structure.Read(scope, knownVersion, stop);
        return level is { } snapshot ? (snapshot.Version, snapshot.Materialize(scope, stop)) : null;
    }

    internal bool TogglePin(long id)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var entry)) return false;
            if (entry.Node is { } node)
            {
                // Pins never consume the entire history and remain subject to the memory safety limit.
                if (_pinned >= Math.Min(1_000, _capacity / 4) || TotalEstimatedBytes >= _memoryBudget) return false;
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
            _domainVersion++;
            _authorityIds.Clear();
            Array.Clear(_methodCounts);
            _structure.Clear();
            _pinned = _active = 0;
            _evicted = _coalesced = _estimatedBytes = 0;
            MarkReset();
        }
    }

    internal TrafficChanges? TakeChanges(bool reset = false, string? authority = null, int requiredMethod = -1,
        long appliedDomainVersion = -1)
    {
        lock (_gate)
        {
            if (_maxAge.HasValue) Trim(DateTime.UtcNow);
            if (reset) MarkReset();
            if (!_reset && _changed.Count == 0 && _removed.Count == 0) return null;

            RequestInfo[] requests;
            if (!_reset)
            {
                requests = new RequestInfo[_changed.Count];
                int index = 0;
                foreach (var id in _changed) requests[index++] = _entries[id].Info;
            }
            else if (requiredMethod >= 0 && _methodCounts[requiredMethod] == 0) requests = [];
            else requests = ReadSnapshot(authority);
            var resetsDomains = _reset && appliedDomainVersion != _domainVersion;
            var domains = resetsDomains ? _domains.Values.ToArray() : _dirtyDomains.Select(key =>
                _domains.TryGetValue(key, out var stats) ? stats : new DomainStatistics(key, 0, 0, 0, default)).ToArray();
            var result = new TrafficChanges(_generation, _reset, requests, _removed.ToArray(), domains,
                _entries.Count, _active, _domains.Count, _evicted, _coalesced, ++_snapshotVersion, _domainVersion, resetsDomains);
            _reset = false;
            _changed.Clear();
            _removed.Clear();
            _dirtyDomains.Clear();
            return result;
        }
    }

    // Bounded histogram and no per-row index. If the whole ledger lacks a required method,
    // a reset has no candidates, but it still drains domain state and preserves later deltas.
    internal static int MethodSlot(string? method)
    {
        var exact = method switch
        {
            "GET" => 0, "POST" => 1, "PUT" => 2, "PATCH" => 3, "DELETE" => 4,
            "HEAD" => 5, "OPTIONS" => 6, "CONNECT" => 7, "TRACE" => 8,
            _ => -1
        };
        if (exact >= 0 || method is null) return exact;
        for (int i = 0; i < IndexedMethods.Length; i++)
            if (method.Equals(IndexedMethods[i], StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    private void CountMethod(string method, int delta)
    {
        var slot = MethodSlot(method);
        if (slot >= 0) _methodCounts[slot] += delta;
    }

    private void AddAuthorityId(RequestInfo info)
    {
        if (!_authorityIds.TryGetValue(info.Domain, out var ids))
            _authorityIds.Add(info.Domain, ids = []);
        ids.Add(info.Sequence);
    }

    private void RemoveAuthorityId(RequestInfo info)
    {
        var ids = _authorityIds[info.Domain];
        ids.Remove(info.Sequence);
        if (ids.Count == 0) _authorityIds.Remove(info.Domain);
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
            var next = new DomainStatistics(key, count, stats.Active + activeDelta, stats.Errors + errorDelta,
                activity > stats.LastActivity ? activity : stats.LastActivity);
            if (next == stats) return;
            _domains[key] = next;
        }
        _domainVersion++;
        if (!_reset) _dirtyDomains.Add(key);
    }

    private void Trim(DateTime utcNow)
    {
        while (_evictable.First is { } first)
        {
            if (_entries.Count <= _capacity && TotalEstimatedBytes <= _memoryBudget &&
                (!_maxAge.HasValue || _entries[first.Value].Info.Time >= utcNow - _maxAge.Value)) break;
            RemoveCore(first.Value);
            _evicted++;
        }
        while (_entries.Count > _capacity || TotalEstimatedBytes > _memoryBudget)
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
        RemoveAuthorityId(entry.Info);
        CountMethod(entry.Info.Method, -1);
        _structure.Change(entry.Info, null);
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
