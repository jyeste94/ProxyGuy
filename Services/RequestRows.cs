using System.Collections;
using System.Collections.Specialized;
using ProxyGuy.Models;

namespace ProxyGuy.Services;

// One UI-owned projection of immutable retained records. Native consumers index IDs;
// only the row template asks for a presentation model. No model is created by Snapshot().
public sealed class RequestRows : IList, INotifyCollectionChanged
{
    internal const int CacheCapacity = 512;
    private readonly Dictionary<long, LinkedListNode<RequestItem>> _cached = new(CacheCapacity);
    private readonly LinkedList<RequestItem> _recent = new();
    private readonly Dictionary<RequestItem, int> _realized = new();
    private RequestInfo[] _data = [];
    private Dictionary<long, RequestInfo>? _sortedLookup;
    private TrafficOrder _order = new("ID", false);
    private int _head;
    private long _generation;
    private int _count;

    public int Count => _count;
    internal int CachedModels => _cached.Count;
    internal long ModelsCreated { get; private set; }
    internal long ResetVersion { get; private set; }
    internal long Generation => _generation;
    internal long ProjectionVersion { get; private set; }
    public event NotifyCollectionChangedEventHandler? CollectionChanged;
    internal event Action<NotifyCollectionChangedAction, int, long>? IndexChanged;

    internal RequestInfo At(int index)
    {
        if ((uint)index >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(index));
        return _data[Slot(index)];
    }

    private int Slot(int index)
    {
        var slot = _head + index;
        return slot >= _data.Length ? slot - _data.Length : slot;
    }

    internal RequestInfo[] Snapshot()
    {
        var result = new RequestInfo[_count];
        CopySnapshots(result);
        return result;
    }

    private void CopySnapshots(RequestInfo[] destination)
    {
        var span = _data.AsSpan();
        var first = Math.Min(_count, span.Length - _head);
        span.Slice(_head, first).CopyTo(destination);
        span[..(_count - first)].CopyTo(destination.AsSpan(first));
    }

    internal RequestItem ModelAt(int index) => Model(At(index));

    internal RequestItem Model(RequestInfo snapshot)
    {
        if (_cached.TryGetValue(snapshot.Sequence, out var node))
        {
            var row = node.Value;
            if (row.Snapshot.Generation == snapshot.Generation)
            {
                Refresh(row, snapshot);
                _recent.Remove(node);
                _recent.AddFirst(node);
                return row;
            }
            _cached.Remove(snapshot.Sequence);
            _recent.Remove(node);
        }
        foreach (var row in _realized.Keys)
            if (row.Id == snapshot.Sequence && row.Snapshot.Generation == snapshot.Generation)
            {
                Refresh(row, snapshot);
                return row;
            }
        if (_cached.Count == CacheCapacity)
        {
            node = _recent.Last!;
            _recent.RemoveLast();
            _cached.Remove(node.Value.Id);
            node.Value = new RequestItem(snapshot);
            _recent.AddFirst(node);
        }
        else node = _recent.AddFirst(new RequestItem(snapshot));
        ModelsCreated++;
        _cached.Add(snapshot.Sequence, node);
        return node.Value;
    }

    internal void Retain(RequestItem model) => _realized[model] = _realized.GetValueOrDefault(model) + 1;

    internal void Release(RequestItem model)
    {
        if (!_realized.TryGetValue(model, out var count)) return;
        if (count == 1) _realized.Remove(model);
        else _realized[model] = count - 1;
    }

    internal void Reset(RequestInfo[] sorted, Dictionary<long, RequestInfo>? lookup, TrafficOrder order, long generation)
    {
        if (generation != _generation)
        {
            _cached.Clear();
            _recent.Clear();
            _generation = generation;
        }
        _data = sorted;
        _sortedLookup = lookup;
        _order = order;
        _count = sorted.Length;
        _head = 0;
        ResetVersion++;
        ProjectionVersion++;
        for (var cached = _recent.First; cached != null;)
        {
            var next = cached.Next;
            if (IndexOf(cached.Value.Id) < 0)
            {
                _cached.Remove(cached.Value.Id);
                _recent.Remove(cached);
            }
            cached = next;
        }
        foreach (var row in _realized.Keys)
        {
            var index = row.Snapshot.Generation == generation ? IndexOf(row.Id) : -1;
            if (index >= 0) Refresh(row, At(index));
        }
        IndexChanged?.Invoke(NotifyCollectionChangedAction.Reset, -1, 0);
        CollectionChanged?.Invoke(this, new(NotifyCollectionChangedAction.Reset));
    }

    internal int IndexOf(long id)
    {
        if (_sortedLookup is { } lookup)
            return lookup.TryGetValue(id, out var snapshot) ? Find(snapshot) : -1;
        var index = FindId(id);
        return index < _count && At(index).Sequence == id ? index : -1;
    }

    internal int AnchorIndex(long id, int previousIndex)
    {
        if (_count == 0) return -1;
        var exact = IndexOf(id);
        if (exact >= 0) return exact;
        return Math.Min(_count - 1, _sortedLookup is null ? FindId(id) : Math.Max(0, previousIndex));
    }

    internal int EdgeIndex(bool latest)
    {
        if (_count == 0) return -1;
        if (_sortedLookup is null) return latest != _order.Descending ? _count - 1 : 0;
        var result = 0;
        for (int i = 1; i < _count; i++)
            if (latest ? At(i).Sequence > At(result).Sequence : At(i).Sequence < At(result).Sequence) result = i;
        return result;
    }

    private int FindId(long id)
    {
        var lo = 0;
        var hi = _count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            var current = At(mid).Sequence;
            if (_order.Descending ? current > id : current < id) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private int Find(RequestInfo snapshot)
    {
        if (_sortedLookup is null) return FindId(snapshot.Sequence);
        var lo = 0;
        var hi = _count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (_order.Compare(At(mid), snapshot) < 0) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    internal bool Remove(long id)
    {
        var index = IndexOf(id);
        if (index < 0) return false;
        DropAt(index);
        return true;
    }

    // An unchanged sort key updates a realized row in place without notifying the native list.
    internal bool Upsert(RequestInfo snapshot, out bool moved)
    {
        moved = false;
        if (snapshot.Generation != _generation) return false;
        var index = IndexOf(snapshot.Sequence);
        if (index >= 0)
        {
            var previous = At(index);
            if (previous.Generation == snapshot.Generation && previous.Revision > snapshot.Revision) return false;
            if (_order.Column == "ID" ||
                ((index == 0 || _order.Compare(At(index - 1), snapshot) < 0) &&
                 (index + 1 == _count || _order.Compare(snapshot, At(index + 1)) < 0)))
            {
                _data[Slot(index)] = snapshot;
                if (_sortedLookup != null) _sortedLookup[snapshot.Sequence] = snapshot;
                UpdateModel(snapshot);
                return false;
            }
            DropAt(index, forgetModel: false);
            moved = true;
        }
        InsertAt(Find(snapshot), snapshot);
        UpdateModel(snapshot);
        return index < 0;
    }

    private void UpdateModel(RequestInfo snapshot)
    {
        if (_cached.TryGetValue(snapshot.Sequence, out var node)) Refresh(node.Value, snapshot);
        foreach (var row in _realized.Keys)
            if (row.Id == snapshot.Sequence) Refresh(row, snapshot);
    }

    private static void Refresh(RequestItem row, RequestInfo snapshot)
    {
        var current = row.Snapshot;
        if (current.Generation == snapshot.Generation && current.Revision <= snapshot.Revision &&
            !ReferenceEquals(current, snapshot)) row.Apply(snapshot);
    }

    private void InsertAt(int index, RequestInfo snapshot)
    {
        if (_count == _data.Length)
        {
            var larger = new RequestInfo[Math.Max(16, _count + Math.Max(_count / 2, 1))];
            CopySnapshots(larger);
            _data = larger;
            _head = 0;
        }
        if (index < _count / 2)
        {
            _head = _head == 0 ? _data.Length - 1 : _head - 1;
            for (int i = 0; i < index; i++) _data[Slot(i)] = _data[Slot(i + 1)];
        }
        else for (int i = _count; i > index; i--) _data[Slot(i)] = _data[Slot(i - 1)];
        _data[Slot(index)] = snapshot;
        _count++;
        _sortedLookup?.Add(snapshot.Sequence, snapshot);
        ProjectionVersion++;
        IndexChanged?.Invoke(NotifyCollectionChangedAction.Add, index, snapshot.Sequence);
        CollectionChanged?.Invoke(this, new(NotifyCollectionChangedAction.Add, Model(snapshot), index));
    }

    private void DropAt(int index, bool forgetModel = true)
    {
        var old = At(index);
        if (index < _count / 2)
        {
            for (int i = index; i > 0; i--) _data[Slot(i)] = _data[Slot(i - 1)];
            _data[_head] = null!;
            _head = Slot(1);
        }
        else
        {
            for (int i = index; i < _count - 1; i++) _data[Slot(i)] = _data[Slot(i + 1)];
            _data[Slot(_count - 1)] = null!;
        }
        _count--;
        _sortedLookup?.Remove(old.Sequence);
        ProjectionVersion++;
        IndexChanged?.Invoke(NotifyCollectionChangedAction.Remove, index, old.Sequence);
        CollectionChanged?.Invoke(this, new(NotifyCollectionChangedAction.Remove, Model(old), index));
        if (forgetModel && _cached.Remove(old.Sequence, out var entry)) _recent.Remove(entry);
    }

    bool IList.IsFixedSize => false;
    bool IList.IsReadOnly => true;
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => this;
    object? IList.this[int index] { get => ModelAt(index); set => throw new NotSupportedException(); }
    int IList.IndexOf(object? value) => value is RequestItem row && row.Snapshot.Generation == _generation ? IndexOf(row.Id) : -1;
    bool IList.Contains(object? value) => ((IList)this).IndexOf(value) >= 0;
    void ICollection.CopyTo(Array array, int index) { for (int i = 0; i < _count; i++) array.SetValue(ModelAt(i), index + i); }
    public IEnumerator GetEnumerator() { for (int i = 0; i < _count; i++) yield return ModelAt(i); }
    int IList.Add(object? value) => throw new NotSupportedException();
    void IList.Clear() => throw new NotSupportedException();
    void IList.Insert(int index, object? value) => throw new NotSupportedException();
    void IList.Remove(object? value) => throw new NotSupportedException();
    void IList.RemoveAt(int index) => throw new NotSupportedException();
}
