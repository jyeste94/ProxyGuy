namespace ProxyGuy.Services;

// Owned by TrafficSession's gate. Only the revision signal may be read without it.
internal sealed class UrlStructureIndex
{
    private const int BranchBytes = 72;
    private const int CounterBytes = 32;
    private const int MapBytes = 96;
    private const int SlotBytes = 40; // Dictionary entry and bucket.
    private readonly Node _root = new("", null);
    private long _version;

    internal long Version => Volatile.Read(ref _version);
    internal long EstimatedBytes { get; private set; }

    internal void Change(RequestInfo? previous, RequestInfo? current)
    {
        if (previous?.Method == "CONNECT") previous = null;
        if (current?.Method == "CONNECT") current = null;
        if (previous is null && current is null) return;
        if (previous is not null && current is not null && previous.Domain == current.Domain &&
            (previous.Authority.Path == current.Authority.Path ||
             UrlStructure.Route(previous.Authority.Path).SequenceEqual(UrlStructure.Route(current.Authority.Path)))) return;

        ReadOnlyMemory<char> toName = default, fromName = default;
        // Find the destination first: a previous leaf can now be a branch if the new path extends it.
        var to = current is null ? null : RouteParent(current, add: true, out toName);
        var from = previous is null ? null : RouteParent(previous, add: false, out fromName);
        if (to is not null) to = ChangeEndpoint(to, toName, 1);
        if (from is not null) from = ChangeEndpoint(from, fromName, -1);

        var version = _version + 1;
        // A move's common ancestors keep their totals. Only the common level itself changes.
        while (!ReferenceEquals(from, to))
        {
            if (to is not null && (from is null || to.Depth >= from.Depth))
            {
                to.Count++;
                to.Version = version;
                to = to.Parent;
            }
            else if (from is not null)
            {
                from.Count--;
                from.Version = version;
                var parent = from.Parent;
                if (parent is not null)
                {
                    if (from.Count == 0) RemoveChild(parent, from);
                    else CompactEndpoint(parent, from);
                }
                from = parent;
            }
        }
        if (from is not null)
        {
            from.Version = version;
            if (from.Parent is { } parent) CompactEndpoint(parent, from);
        }
        Volatile.Write(ref _version, version);
    }

    internal void Clear()
    {
        if (_root.Count == 0) return;
        _root.Count = 0;
        _root.OnlyChild = null;
        _root.Children = null;
        EstimatedBytes = 0;
        _root.Version = _version + 1;
        Volatile.Write(ref _version, _root.Version);
    }

    internal Level? Read(UrlScope? scope, long knownVersion, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var childAtScope = scope is { } parent ? FindScope(parent) : _root;
        if (childAtScope is not Node node)
        {
            // Exact count is the entire visible leaf level. Disjoint token ranges distinguish
            // it from a branch revision, a missing node (0), and an initial read (-1).
            int exact = childAtScope is null ? 0 : CountOf(childAtScope);
            long version = exact == 0 ? 0 : (long)int.MinValue - exact;
            return version == knownVersion ? null : new(version, exact, []);
        }

        if (node.Version == knownVersion) return null;
        if (node.Children is not { } map)
            return new(node.Version, node.Exact, node.OnlyChild is { } only ? [new(NameOf(only), CountOf(only))] : []);

        var children = new Child[map.Count];
        int i = 0;
        foreach (var child in map.Values)
        {
            stop.ThrowIfCancellationRequested();
            children[i++] = new(NameOf(child), CountOf(child));
        }
        return new(node.Version, node.Exact, children);
    }

    private object? FindScope(UrlScope scope)
    {
        if (scope.Exact) return null;
        var child = _root.Find(scope.Authority.AsMemory());
        var path = scope.Path.AsMemory();
        if (path.IsEmpty) return child;
        if (path.Span[0] != '/') return null;
        int offset = 1;
        while (child is Node branch && offset <= path.Length)
            child = branch.Find(NextSegment(path, ref offset));
        return offset > path.Length ? child : null;
    }

    private Node RouteParent(RequestInfo request, bool add, out ReadOnlyMemory<char> name)
    {
        var domain = request.Domain;
        var branch = add ? GetOrPromote(_root, domain.AsMemory(), domain) : (Node)_root.Find(domain.AsMemory())!;
        var path = UrlStructure.RoutePath(request.Authority.Path);
        int offset = 1;
        name = NextSegment(path, ref offset);
        while (offset <= path.Length)
        {
            branch = add ? GetOrPromote(branch, name) : (Node)branch.Find(name)!;
            name = NextSegment(path, ref offset);
        }
        return branch;
    }

    private static ReadOnlyMemory<char> NextSegment(ReadOnlyMemory<char> path, ref int offset)
    {
        var remaining = path[offset..];
        var slash = remaining.Span.IndexOf('/');
        if (slash < 0)
        {
            offset = path.Length + 1;
            return remaining;
        }
        offset += slash + 1;
        return remaining[..slash];
    }

    private Node GetOrPromote(Node parent, ReadOnlyMemory<char> name, string? domain = null)
    {
        switch (parent.Find(name))
        {
            case Node branch:
                return branch;
            case { } leaf:
                int count = CountOf(leaf);
                var promoted = new Node(NameOf(leaf), parent) { Count = count, Exact = count };
                ReplaceChild(parent, leaf, promoted);
                return promoted;
            default:
                var created = new Node(domain ?? name.ToString(), parent);
                AddChild(parent, created);
                return created;
        }
    }

    private Node ChangeEndpoint(Node parent, ReadOnlyMemory<char> name, int delta)
    {
        switch (parent.Find(name))
        {
            case Node branch:
                branch.Exact += delta;
                return branch;
            case EndpointCount counter:
                if (delta < 0 && counter.Count == 2) ReplaceChild(parent, counter, counter.Name);
                else counter.Count += delta;
                break;
            case string single:
                if (delta < 0) RemoveChild(parent, single);
                else ReplaceChild(parent, single, new EndpointCount(single, 2));
                break;
            default:
                // Copy just this segment, not a slice retaining a request target or its query.
                AddChild(parent, name.ToString());
                break;
        }
        return parent;
    }

    private void CompactEndpoint(Node parent, Node branch)
    {
        if (branch.Depth > 1 && branch.OnlyChild is null && branch.Children is null)
            ReplaceChild(parent, branch, branch.Exact == 1 ? branch.Name : new EndpointCount(branch.Name, branch.Exact));
    }

    private void ReplaceChild(Node parent, object before, object after)
    {
        EstimatedBytes += StorageBytes(after) - StorageBytes(before);
        if (parent.Children is { } map) map[NameOf(after).AsMemory()] = after;
        else parent.OnlyChild = after;
    }

    private void AddChild(Node parent, object child)
    {
        var name = NameOf(child);
        EstimatedBytes += StringBytes(name) + StorageBytes(child);
        var key = name.AsMemory();
        if (parent.Children is { } map)
        {
            var capacity = map.EnsureCapacity(0);
            map.Add(key, child);
            EstimatedBytes += (long)SlotBytes * (map.EnsureCapacity(0) - capacity);
        }
        else if (parent.OnlyChild is { } only)
        {
            map = new(2, SegmentComparer.Ordinal) { [NameOf(only).AsMemory()] = only, [key] = child };
            parent.OnlyChild = null;
            parent.Children = map;
            EstimatedBytes += MapBytes + (long)SlotBytes * map.EnsureCapacity(0);
        }
        else parent.OnlyChild = child;
    }

    private void RemoveChild(Node parent, object child)
    {
        var name = NameOf(child);
        EstimatedBytes -= StringBytes(name) + StorageBytes(child);
        if (parent.Children is not { } map)
        {
            parent.OnlyChild = null;
            return;
        }

        var capacity = map.EnsureCapacity(0);
        map.Remove(name.AsMemory());
        if (map.Count == 1)
        {
            foreach (var last in map.Values) parent.OnlyChild = last;
            parent.Children = null;
            EstimatedBytes -= MapBytes + (long)SlotBytes * capacity;
        }
        else if (map.Count <= capacity / 4)
        {
            // Released branches must not keep their historical fan-out alive through bucket arrays.
            map.TrimExcess();
            EstimatedBytes -= (long)SlotBytes * (capacity - map.EnsureCapacity(0));
        }
    }

    private static long StringBytes(string name) => 24 + ((2L * name.Length + 7) & ~7L);

    // The key's string doubles as its value for singletons. Duplicates keep only a small count;
    // only paths with descendants (and authority roots) need branch objects and revision numbers.
    private static int StorageBytes(object child) => child switch
    {
        Node => BranchBytes,
        EndpointCount => CounterBytes,
        _ => 0
    };

    private static string NameOf(object child) => child switch
    {
        Node branch => branch.Name,
        EndpointCount count => count.Name,
        _ => (string)child
    };

    private static int CountOf(object child) => child switch
    {
        Node branch => branch.Count,
        EndpointCount count => count.Count,
        _ => 1
    };

    private sealed class EndpointCount(string name, int count)
    {
        internal readonly string Name = name;
        internal int Count = count;
    }

    private sealed class Node(string name, Node? parent)
    {
        internal readonly string Name = name;
        internal readonly Node? Parent = parent;
        internal readonly int Depth = parent is null ? 0 : parent.Depth + 1;
        internal object? OnlyChild;
        internal Dictionary<ReadOnlyMemory<char>, object>? Children;
        internal int Count;
        internal int Exact;
        internal long Version;

        internal object? Find(ReadOnlyMemory<char> name) => Children is { } map ? map.GetValueOrDefault(name) :
            OnlyChild is { } only && name.Span.SequenceEqual(NameOf(only)) ? only : null;
    }

    private sealed class SegmentComparer : IEqualityComparer<ReadOnlyMemory<char>>
    {
        internal static readonly SegmentComparer Ordinal = new();
        public bool Equals(ReadOnlyMemory<char> x, ReadOnlyMemory<char> y) => x.Span.SequenceEqual(y.Span);
        public int GetHashCode(ReadOnlyMemory<char> key) => string.GetHashCode(key.Span, StringComparison.Ordinal);
    }

    internal readonly record struct Child(string Name, int Count);

    internal readonly record struct Level(long Version, int Exact, Child[] Children)
    {
        internal UrlStructureNode[] Materialize(UrlScope? scope, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            if (Children.Length > 1)
            {
                if (scope is null)
                    Array.Sort(Children, static (a, b) =>
                    {
                        var order = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
                        return order != 0 ? order : string.CompareOrdinal(a.Name, b.Name);
                    });
                else Array.Sort(Children, static (a, b) => string.CompareOrdinal(a.Name, b.Name));
            }

            stop.ThrowIfCancellationRequested();
            if (Children.Length == 0 && Exact == 0) return [];
            var result = new UrlStructureNode[Children.Length + (Exact == 0 ? 0 : 1)];
            int i = 0;
            if (scope is not { } parent)
            {
                foreach (var child in Children)
                {
                    stop.ThrowIfCancellationRequested();
                    result[i++] = new(child.Name, child.Name, "", false, child.Count);
                }
                return result;
            }

            if (Exact != 0) result[i++] = new("This endpoint", parent.Authority, parent.Path, true, Exact);
            foreach (var child in Children)
            {
                stop.ThrowIfCancellationRequested();
                var path = string.Concat(parent.Path, "/", child.Name);
                var label = child.Name.Length == 0 ? "/ (empty segment)" : parent.Path.Length == 0 ? path : "/" + child.Name;
                result[i++] = new(label, parent.Authority, path, false, child.Count);
            }
            return result;
        }
    }
}
