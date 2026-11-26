using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using ProxyGuy.Models;

namespace ProxyGuy.Helpers;

internal static class SessionArchive
{
    internal const string Extension = ".pgsession";
    private static readonly byte[] Magic = "ProxyGuy session\0v1\n"u8.ToArray();
    private const int MaxRowMetadata = 1024 * 1024;
    private const long MaxMetadataBytes = 128L * 1024 * 1024;

    // Each row starts with a little-endian metadata length, then JSON and the raw request/response
    // bytes (whose lengths are in that metadata). A zero metadata length terminates the archive.
    internal static async Task<int> WriteAsync(Stream destination, IReadOnlyList<RequestInfo> requests,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (requests.Count > TrafficFileInput.MaxEntries)
            throw new InvalidDataException("The session has too many requests for a local archive.");

        await destination.WriteAsync(Magic, cancellationToken).ConfigureAwait(false);
        var prefix = new byte[sizeof(int)];
        var metadata = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(metadata);
        byte[]? copyBuffer = null;
        long metadataBytes = 0;
        var remainingBodyBytes = TrafficFileInput.MaxBodyBytes;
        var unavailableBodies = 0;
        try
        {
            foreach (var request in requests)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var requestBody = OpenBody(request.RequestPayload, ref remainingBodyBytes);
                await using var requestStream = requestBody.Stream;
                var responseBody = OpenBody(request.ResponsePayload, ref remainingBodyBytes);
                await using var responseStream = responseBody.Stream;
                if (requestBody.Metadata.Unavailable) unavailableBodies++;
                if (responseBody.Metadata.Unavailable) unavailableBodies++;

                JsonSerializer.Serialize(writer, Row.FromRequest(request, requestBody.Metadata, responseBody.Metadata),
                    SessionArchiveJsonContext.Default.Row);
                writer.Flush();
                metadataBytes += metadata.WrittenCount;
                if (metadata.WrittenCount > MaxRowMetadata || metadataBytes > MaxMetadataBytes)
                    throw new InvalidDataException("The session metadata exceeds the local archive limit.");

                BinaryPrimitives.WriteInt32LittleEndian(prefix, metadata.WrittenCount);
                await destination.WriteAsync(prefix, cancellationToken).ConfigureAwait(false);
                await destination.WriteAsync(metadata.WrittenMemory, cancellationToken).ConfigureAwait(false);
                metadata.Clear();
                writer.Reset(metadata);

                if (requestStream != null || responseStream != null)
                    copyBuffer ??= ArrayPool<byte>.Shared.Rent(64 * 1024);
                await WriteBodyAsync(destination, requestBody, copyBuffer, cancellationToken).ConfigureAwait(false);
                await WriteBodyAsync(destination, responseBody, copyBuffer, cancellationToken).ConfigureAwait(false);
            }

            BinaryPrimitives.WriteInt32LittleEndian(prefix, 0);
            await destination.WriteAsync(prefix, cancellationToken).ConfigureAwait(false);
            return unavailableBodies;
        }
        finally
        {
            if (copyBuffer != null) ArrayPool<byte>.Shared.Return(copyBuffer, clearArray: true);
        }
    }

    internal static async Task ReadAsync(Stream source, TrafficFileInput input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var magic = new byte[Magic.Length];
        await source.ReadExactlyAsync(magic, cancellationToken).ConfigureAwait(false);
        if (!magic.AsSpan().SequenceEqual(Magic))
            throw new InvalidDataException("Not a supported ProxyGuy session archive.");

        var prefix = new byte[sizeof(int)];
        byte[] metadata = [];
        long metadataBytes = 0;
        var remainingBodyBytes = TrafficFileInput.MaxBodyBytes;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await source.ReadExactlyAsync(prefix, cancellationToken).ConfigureAwait(false);
            var size = BinaryPrimitives.ReadInt32LittleEndian(prefix);
            if (size == 0) break;
            if (size < 0 || size > MaxRowMetadata || (metadataBytes += size) > MaxMetadataBytes)
                throw new InvalidDataException("The session metadata exceeds the local archive limit.");
            if (input.Requests.Count >= TrafficFileInput.MaxEntries)
                throw new InvalidDataException("The session archive contains too many requests.");

            if (metadata.Length < size) metadata = new byte[Math.Min(MaxRowMetadata, Math.Max(metadata.Length * 2, size))];
            await source.ReadExactlyAsync(metadata.AsMemory(0, size), cancellationToken).ConfigureAwait(false);
            var row = JsonSerializer.Deserialize(metadata.AsSpan(0, size), SessionArchiveJsonContext.Default.Row);
            row.Validate();
            var sequence = input.AllocateSequence();
            var requestBody = await ReadBodyAsync(source, row.Request, remainingBodyBytes, cancellationToken).ConfigureAwait(false);
            remainingBodyBytes -= requestBody?.Length ?? 0;
            var request = await input.StoreBodyAsync(sequence, response: false, row.Request.Describe(), requestBody, cancellationToken)
                .ConfigureAwait(false);
            var responseBody = await ReadBodyAsync(source, row.Response, remainingBodyBytes, cancellationToken).ConfigureAwait(false);
            remainingBodyBytes -= responseBody?.Length ?? 0;
            var response = await input.StoreBodyAsync(sequence, response: true, row.Response.Describe(), responseBody, cancellationToken)
                .ConfigureAwait(false);
            input.Add(row.ToRequest(sequence, input.Generation, request, response));
        }
        if (await source.ReadAsync(prefix.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) != 0)
            throw new InvalidDataException("The session archive contains unexpected trailing data.");
    }

    private static BodyForWrite OpenBody(CapturedBody body, ref long remainingBodyBytes)
    {
        var metadata = new BodyMetadata(body.State == BodyState.Loading ? BodyState.ReadError : body.State,
            body.DeclaredBytes, null, body.ContentType, body.ContentEncoding)
        {
            ObservedBytes = body.ObservedBytes, DecodedLimit = body.DecodedLimit
        };
        if (!body.HasStoredBytes) return new(metadata);
        if (body.StoredBytes is not (>= 0 and <= BodyCaptureOptions.WireSafetyLimit))
            return new(metadata with { State = BodyState.Omitted });
        var length = body.StoredBytes.Value;
        if (length > remainingBodyBytes)
            return new(metadata with { State = BodyState.QuotaExceeded });

        if (body.InlineBytes is { } bytes && bytes.Length == length)
        {
            remainingBodyBytes -= length;
            return new(metadata with { StoredBytes = length }, bytes);
        }

        Stream? stream = null;
        try
        {
            stream = BodyStorage.OpenRead(body);
            if (stream?.Length == length)
            {
                remainingBodyBytes -= length;
                return new(metadata with { StoredBytes = length }, Stream: stream);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A retained snapshot can outlive bodies evicted during a live save.
        }
        stream?.Dispose();
        return new(metadata with { State = BodyState.ReadError });
    }

    private static async ValueTask WriteBodyAsync(Stream destination, BodyForWrite body, byte[]? copyBuffer,
        CancellationToken cancellationToken)
    {
        if (body.Stream != null && body.Metadata.StoredBytes is > 0)
        {
            var remaining = body.Metadata.StoredBytes.Value;
            while (remaining > 0)
            {
                var bytes = copyBuffer.AsMemory(0, Math.Min(copyBuffer!.Length, remaining));
                await body.Stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
                await destination.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                remaining -= bytes.Length;
            }
        }
        else if (!body.Inline.IsEmpty)
        {
            await destination.WriteAsync(body.Inline, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async ValueTask<byte[]?> ReadBodyAsync(Stream source, BodyMetadata metadata, long remainingBytes,
        CancellationToken cancellationToken)
    {
        if (metadata.StoredBytes is not { } length) return null;
        if (length > remainingBytes) throw new InvalidDataException("The session archive exceeds the body byte limit.");
        if (length == 0) return [];
        var bytes = GC.AllocateUninitializedArray<byte>(length);
        await source.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        return bytes;
    }

    private readonly record struct BodyForWrite(BodyMetadata Metadata, ReadOnlyMemory<byte> Inline = default, Stream? Stream = null);

    internal readonly record struct BodyMetadata(BodyState State, long? DeclaredBytes, int? StoredBytes,
        string? ContentType, string? ContentEncoding)
    {
        public long? ObservedBytes { get; init; }
        public int? DecodedLimit { get; init; }
        internal bool Unavailable => State is not (BodyState.Available or BodyState.Empty or BodyState.None);

        internal CapturedBody Describe() => new()
        {
            State = State, DeclaredBytes = DeclaredBytes, ContentType = ContentType, ContentEncoding = ContentEncoding,
            ObservedBytes = ObservedBytes, DecodedLimit = DecodedLimit
        };

        internal bool IsValid => Enum.IsDefined(State) && DeclaredBytes is not < 0 && ObservedBytes is not < 0 &&
            (DecodedLimit == null || (DecodedLimit is > 0 and <= BodyCaptureOptions.DecodedSafetyLimit)) &&
            (State switch
            {
                BodyState.Available => StoredBytes is >= 0 and <= BodyCaptureOptions.WireSafetyLimit,
                BodyState.Truncated => StoredBytes is > 0 and <= BodyCaptureOptions.WireSafetyLimit,
                BodyState.Empty => StoredBytes == 0,
                BodyState.Loading => false,
                _ => StoredBytes == null
            });
    }

    internal readonly record struct Row
    {
        public required int Revision { get; init; }
        public required DateTime Time { get; init; }
        public required string Method { get; init; }
        public required string Url { get; init; }
        public Guid ConnectionId { get; init; }
        public string? Protocol { get; init; }
        public string? ResponseProtocol { get; init; }
        public string? ReasonPhrase { get; init; }
        public int StatusCode { get; init; }
        public required string Status { get; init; }
        public bool IsActive { get; init; }
        public bool IsPinned { get; init; }
        public DateTime? ResponseStartedAt { get; init; }
        public TimeSpan? Ttfb { get; init; }
        public TimeSpan? Duration { get; init; }
        public DateTime? CompletedAt { get; init; }
        public ImmutableArray<KeyValuePair<string, string>> RequestHeaders { get; init; }
        public ImmutableArray<KeyValuePair<string, string>> ResponseHeaders { get; init; }
        public required BodyMetadata Request { get; init; }
        public required BodyMetadata Response { get; init; }

        internal void Validate()
        {
            if (Revision < 0 || Method == null || Url == null || Status == null ||
                !HeadersAreValid(RequestHeaders) || !HeadersAreValid(ResponseHeaders) || !Request.IsValid || !Response.IsValid)
                throw new InvalidDataException("The session archive contains invalid request metadata.");
        }

        private static bool HeadersAreValid(ImmutableArray<KeyValuePair<string, string>> headers)
        {
            if (headers.IsDefault) return true;
            foreach (var header in headers)
                if (header.Key == null || header.Value == null) return false;
            return true;
        }

        internal static Row FromRequest(RequestInfo info, BodyMetadata request, BodyMetadata response) => new()
        {
            Revision = info.Revision, Time = info.Time, Method = info.Method, Url = info.Url, Status = info.Status,
            ConnectionId = info.ConnectionId, Protocol = info.Protocol, ResponseProtocol = info.ResponseProtocol,
            ReasonPhrase = info.ReasonPhrase, StatusCode = info.StatusCode, IsActive = info.IsActive, IsPinned = info.IsPinned,
            ResponseStartedAt = info.ResponseStartedAt, Ttfb = info.Ttfb, Duration = info.Duration, CompletedAt = info.CompletedAt,
            RequestHeaders = info.RequestHeaders.IsDefault ? [] : info.RequestHeaders,
            ResponseHeaders = info.ResponseHeaders.IsDefault ? [] : info.ResponseHeaders,
            Request = request, Response = response
        };

        internal RequestInfo ToRequest(long sequence, long generation, CapturedBody request, CapturedBody response) => new()
        {
            Sequence = sequence, Generation = generation, Revision = Revision, Time = Time, Method = Method, Url = Url,
            Authority = TrafficAuthority.Parse(Url), Status = Status, StatusCode = StatusCode, ConnectionId = ConnectionId,
            Protocol = Protocol ?? "", ResponseProtocol = ResponseProtocol ?? "", ReasonPhrase = ReasonPhrase ?? "",
            IsActive = IsActive, IsPinned = IsPinned, ResponseStartedAt = ResponseStartedAt, Ttfb = Ttfb, Duration = Duration,
            CompletedAt = CompletedAt, RequestHeaders = RequestHeaders.IsDefault ? [] : RequestHeaders,
            ResponseHeaders = ResponseHeaders.IsDefault ? [] : ResponseHeaders, RequestPayload = request, ResponsePayload = response
        };
    }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SessionArchive.Row))]
internal sealed partial class SessionArchiveJsonContext : JsonSerializerContext
{
}
