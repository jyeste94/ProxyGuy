namespace ProxyGuy.Models;

internal enum BodyState { None, Available, Omitted, QuotaExceeded, ReadError }

public readonly record struct CapturedBody
{
    internal BodyState State { get; init; }
    public long? DeclaredBytes { get; init; }
    public int? StoredBytes { get; init; }
    public string? ContentType { get; init; }
    public string? ContentEncoding { get; init; }
    internal byte[]? InlineBytes { get; init; }
    internal string? Path { get; init; }

    public bool IsAvailable => State == BodyState.Available;
    public bool HasBody => State != BodyState.None;
    public string StateText => State switch
    {
        BodyState.Available => "",
        BodyState.Omitted => "Body not captured (size or encoding cannot be buffered safely)",
        BodyState.QuotaExceeded => "Body not captured (storage quota reached)",
        BodyState.ReadError => "Body unavailable (capture error)",
        _ => "No body"
    };
}
