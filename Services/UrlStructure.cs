namespace ProxyGuy.Services;

public sealed record UrlStructureNode(string Label, string Authority, string Path, bool Exact, int Count)
{
    public string CountLabel => $"{Count:N0}";
}

internal readonly record struct UrlScope(string Authority, string Path, bool Exact)
{
    internal bool Matches(RequestInfo request)
    {
        if (!request.Domain.Equals(Authority, StringComparison.Ordinal) || request.Method == "CONNECT") return false;
        var route = UrlStructure.Route(request.Authority.Path);
        if (Path.Length == 0) return true;
        return route.Equals(Path, StringComparison.Ordinal) || !Exact && route.Length > Path.Length &&
            route.StartsWith(Path, StringComparison.Ordinal) && route[Path.Length] == '/';
    }
}

internal static class UrlStructure
{
    internal static ReadOnlyMemory<char> RoutePath(string? target)
    {
        if (string.IsNullOrEmpty(target) || target[0] != '/') return "/".AsMemory();
        var end = target.AsSpan().IndexOfAny('?', '#');
        return end < 0 ? target.AsMemory() : target.AsMemory(0, end);
    }

    internal static ReadOnlySpan<char> Route(string? target) => RoutePath(target).Span;

    // Scan oracle for parity tests. Matching is ordinal against the original encoded path, so
    // %2F, empty segments, case and repeated queries never merge ledger rows.
    internal static UrlStructureNode[] Children(IEnumerable<RequestInfo> requests, UrlScope? parent, CancellationToken stop)
    {
        if (parent is { Exact: true }) return [];
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var exact = 0;
        foreach (var request in requests)
        {
            stop.ThrowIfCancellationRequested();
            if (request.Method == "CONNECT") continue;
            if (parent is not { } scope) { Increment(counts, request.Domain); continue; }
            if (!scope.Matches(request)) continue;
            var path = Route(request.Authority.Path);
            var offset = scope.Path.Length;
            if (offset == path.Length) { exact++; continue; }
            var next = path[(offset + 1)..].IndexOf('/');
            Increment(counts, (next < 0 ? path : path[..(offset + 1 + next)]).ToString());
        }
        if (parent is not { } node) return counts.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => new UrlStructureNode(p.Key, p.Key, "", false, p.Value)).ToArray();
        var rows = new List<UrlStructureNode>(counts.Count + 1);
        if (exact > 0) rows.Add(new("This endpoint", node.Authority, node.Path, true, exact));
        foreach (var pair in counts.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var segment = pair.Key[(node.Path.Length + 1)..];
            rows.Add(new(segment.Length == 0 ? "/ (empty segment)" : "/" + segment, node.Authority, pair.Key, false, pair.Value));
        }
        return rows.ToArray();
    }

    private static void Increment(Dictionary<string, int> counts, string key)
    {
        ref var count = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(counts, key, out _);
        count++;
    }
}
