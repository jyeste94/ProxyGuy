namespace ProxyGuy.Models;

internal enum BodyState { None, Available, Omitted, QuotaExceeded, ReadError, Empty, Loading, Truncated, Busy, Unsupported }

public readonly record struct CapturedBody
{
    internal BodyState State { get; init; }
    public long? DeclaredBytes { get; init; }
    public int? StoredBytes { get; init; }
    // Complete payload length observed by the proxy, independent of the retained prefix.
    public long? ObservedBytes { get; init; }
    public string? ContentType { get; init; }
    public string? ContentEncoding { get; init; }
    internal int? DecodedLimit { get; init; }
    internal byte[]? InlineBytes { get; init; }
    internal bool InlineReserved { get; init; }
    internal string? Path { get; init; }

    public bool IsAvailable => State is BodyState.Available or BodyState.Empty;
    public bool HasStoredBytes => IsAvailable || (State == BodyState.Truncated && StoredBytes is > 0);
    public bool IsTruncated => State == BodyState.Truncated;
    public bool HasBody => State != BodyState.None;
    public string StateText => State switch
    {
        BodyState.Available => "",
        BodyState.Empty => "Body empty",
        BodyState.Loading => "Body loading",
        BodyState.Truncated => "Body truncated (only a prefix was captured)",
        BodyState.Omitted => "Body not captured (capture policy)",
        BodyState.QuotaExceeded => "Body not captured (storage quota reached)",
        BodyState.Busy => "Body not captured (in-flight capture limit reached)",
        BodyState.Unsupported => "Body unavailable (not exposed by the proxy engine)",
        BodyState.ReadError => "Body unavailable (capture error)",
        _ => "No body"
    };
}
