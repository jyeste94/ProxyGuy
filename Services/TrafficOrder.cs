namespace ProxyGuy.Services;

internal readonly record struct TrafficOrder(string Column, bool Descending) : IComparer<RequestInfo>
{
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
