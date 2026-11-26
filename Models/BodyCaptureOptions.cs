using System.Collections.Immutable;

namespace ProxyGuy.Models;

public enum BodyCaptureMode { MetadataOnly, Text, All }

public sealed record BodyCaptureOptions
{
    public const int DefaultMaxWireBytes = 10 * 1024 * 1024;
    public const int DefaultMaxDecodedBytes = 1024 * 1024;
    public const long DefaultMemoryCacheBytes = 64L * 1024 * 1024;
    public const int WireSafetyLimit = 32 * 1024 * 1024;
    public const int DecodedSafetyLimit = 8 * 1024 * 1024;

    public BodyCaptureMode Mode { get; init; } = BodyCaptureMode.Text;
    public int MaxWireBytes { get; init; } = DefaultMaxWireBytes;
    public int MaxDecodedBytes { get; init; } = DefaultMaxDecodedBytes;
    public int MaxInFlight { get; init; } = 16;
    public long MemoryCacheBytes { get; init; } = DefaultMemoryCacheBytes;
    public ImmutableArray<string> ExcludedMediaTypes { get; init; } = [];

    internal BodyCaptureOptions Normalize() => this with
    {
        Mode = Enum.IsDefined(Mode) ? Mode : BodyCaptureMode.MetadataOnly,
        MaxWireBytes = Math.Clamp(MaxWireBytes, 1, WireSafetyLimit),
        MaxDecodedBytes = Math.Clamp(MaxDecodedBytes, 1, DecodedSafetyLimit),
        MaxInFlight = Math.Clamp(MaxInFlight, 1, 128),
        MemoryCacheBytes = Math.Clamp(MemoryCacheBytes, 0, 256L * 1024 * 1024),
        ExcludedMediaTypes = ExcludedMediaTypes.IsDefault ? [] : ExcludedMediaTypes
    };
}
