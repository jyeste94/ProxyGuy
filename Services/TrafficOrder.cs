namespace ProxyGuy.Services;

internal readonly record struct TrafficOrder(string Column, bool Descending) : IComparer<RequestInfo>
{
    internal void SortProjection(RequestInfo[] rows)
    {
        if (rows.Length < 2) return;
        if (Column != "ID")
        {
            Array.Sort(rows, this);
            return;
        }

        var previous = rows[0].Sequence;
        var min = previous;
        var max = previous;
        var ordered = true;
        for (var i = 1; i < rows.Length; i++)
        {
            var id = rows[i].Sequence;
            ordered &= Descending ? previous >= id : previous <= id;
            min = Math.Min(min, id);
            max = Math.Max(max, id);
            previous = id;
        }
        if (ordered) return;

        // A full rolling ledger reuses dictionary slots, so even contiguous IDs
        // are not always enumerated in order. Restore dense snapshots in place.
        if (unchecked((ulong)max - (ulong)min) == (ulong)(rows.Length - 1))
        {
            for (var index = 0; index < rows.Length; index++)
            {
                while (true)
                {
                    var id = rows[index].Sequence;
                    var target = (int)(Descending ? max - id : id - min);
                    if (target == index) break;
                    if (rows[target].Sequence == id) goto Sparse; // The ledger normally guarantees uniqueness.
                    (rows[index], rows[target]) = (rows[target], rows[index]);
                }
            }
            return;
        }

    Sparse:
        Array.Sort(rows, Descending
            ? static (left, right) => right.Sequence.CompareTo(left.Sequence)
            : static (left, right) => left.Sequence.CompareTo(right.Sequence));
    }

    public int Compare(RequestInfo? a, RequestInfo? b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a == null) return -1;
        if (b == null) return 1;
        var compared = Column switch
        {
            "Method" => StringComparer.OrdinalIgnoreCase.Compare(a.Method, b.Method),
            "Host" => StringComparer.OrdinalIgnoreCase.Compare(a.Domain, b.Domain),
            "Path" => StringComparer.OrdinalIgnoreCase.Compare(a.Authority.Path, b.Authority.Path),
            "Code" => a.StatusCode.CompareTo(b.StatusCode),
            "Status" => StringComparer.OrdinalIgnoreCase.Compare(a.Status, b.Status),
            "Time" => a.Time.CompareTo(b.Time),
            "Duration" => Nullable.Compare(a.Duration, b.Duration),
            "Size" => a.ResponseSizeBytes.CompareTo(b.ResponseSizeBytes),
            "RequestSize" => a.RequestSizeBytes.CompareTo(b.RequestSizeBytes),
            "Protocol" => StringComparer.Ordinal.Compare(a.Protocol, b.Protocol),
            "ContentType" => StringComparer.OrdinalIgnoreCase.Compare(a.ResponsePayload.ContentType, b.ResponsePayload.ContentType),
            "Tool" => StringComparer.Ordinal.Compare(a.Status, b.Status),
            "Pin" => a.IsPinned.CompareTo(b.IsPinned),
            "TTFB" => Nullable.Compare(a.Ttfb, b.Ttfb),
            _ => a.Sequence.CompareTo(b.Sequence)
        };
        if (Descending) compared = -compared;
        return compared != 0 ? compared : a.Sequence.CompareTo(b.Sequence);
    }
}
