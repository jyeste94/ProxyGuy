using System.Collections.Immutable;

using ProxyGuy.Models;

namespace ProxyGuy;

public sealed record RequestInfo
{
    public required long Sequence { get; init; }
    public required long Generation { get; init; }
    public int Revision { get; init; }
    public required DateTime Time { get; init; }
    internal long CapturedTimestamp { get; init; }
    public required string Method { get; init; }
    public required string Url { get; init; }
    public TrafficAuthority Authority { get; init; }
    public string Domain => Authority.Key;
    public Guid ConnectionId { get; init; }
    public string Protocol { get; init; } = "";
    public string ResponseProtocol { get; init; } = "";
    public string ReasonPhrase { get; init; } = "";
    public int StatusCode { get; init; }
    public string Status { get; init; } = "Pending";
    public bool IsActive { get; init; } = true;
    public bool IsError => StatusCode >= 400 || Status is "Failed" or "Cancelled" or "Timeout" or "TLS error";
    public bool IsPinned { get; init; }
    public DateTime? ResponseStartedAt { get; init; }
    public TimeSpan? Ttfb { get; init; }
    public TimeSpan? Duration { get; init; }
    public DateTime? CompletedAt { get; init; }
    public ImmutableArray<KeyValuePair<string, string>> RequestHeaders { get; init; } = [];
    public ImmutableArray<KeyValuePair<string, string>> ResponseHeaders { get; init; } = [];
    public CapturedBody RequestPayload { get; init; }
    public CapturedBody ResponsePayload { get; init; }
    public long RequestSizeBytes => RequestPayload.ObservedBytes ?? RequestPayload.DeclaredBytes ??
        (RequestPayload.IsAvailable ? RequestPayload.StoredBytes : null) ?? -1;
    public long ResponseSizeBytes => ResponsePayload.ObservedBytes ?? ResponsePayload.DeclaredBytes ??
        (ResponsePayload.IsAvailable ? ResponsePayload.StoredBytes : null) ?? -1;
}
