using System.Collections.Immutable;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ProxyGuy.Models;

namespace ProxyGuy.Helpers;

internal static class HarImport
{
    internal const long MaxFileBytes = 32L * 1024 * 1024;
    private const int MaxHeaders = 4_096;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    internal static async Task ReadAsync(Stream source, TrafficFileInput input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (source.CanSeek && source.Length - source.Position > MaxFileBytes) throw TooLarge();
        using var bounded = new HarReadStream(source);
        using var document = await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions { MaxDepth = 32 }, cancellationToken)
            .ConfigureAwait(false);
        var log = Object(document.RootElement, "log", required: true);
        if (Text(log, "version") is not ("1.1" or "1.2")) throw InvalidHar();
        var entries = Property(log, "entries");
        if (entries.ValueKind != JsonValueKind.Array) throw InvalidHar();
        if (entries.GetArrayLength() > TrafficFileInput.MaxEntries)
            throw new InvalidDataException("The HAR contains too many requests.");

        foreach (var entry in entries.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var started = Property(entry, "startedDateTime");
            if (started.ValueKind != JsonValueKind.String || !started.TryGetDateTimeOffset(out var timestamp)) throw InvalidHar();
            var time = timestamp.UtcDateTime;
            var request = Object(entry, "request", required: true);
            var response = Object(entry, "response", required: true);
            var method = Text(request, "method");
            var url = Text(request, "url");
            var status = Property(response, "status");
            if (string.IsNullOrWhiteSpace(method) || string.IsNullOrWhiteSpace(url) ||
                status.ValueKind != JsonValueKind.Number || !status.TryGetInt32(out var statusCode) || statusCode is < 0 or > 999)
                throw InvalidHar();

            var requestHeaders = ReadHeaders(request);
            var responseHeaders = ReadHeaders(response);
            var postData = Object(request, "postData");
            var content = Object(response, "content");
            var requestBase64 = Text(request, "_bodyBase64");
            var sequence = input.AllocateSequence();
            var requestBody = await StoreBodyAsync(input, sequence, false, requestHeaders, Text(postData, "mimeType"),
                Size(request, "bodySize"), null, requestBase64 ?? Text(postData, "text"), requestBase64 == null ? null : "base64",
                postData.ValueKind == JsonValueKind.Object || Text(request, "comment") != null, cancellationToken).ConfigureAwait(false);
            var responseBody = await StoreBodyAsync(input, sequence, true, responseHeaders, Text(content, "mimeType"),
                Size(response, "bodySize"), Size(content, "size"), Text(content, "text"), Text(content, "encoding"),
                Text(content, "comment") != null, cancellationToken).ConfigureAwait(false);
            var duration = Duration(Number(entry, "time"));
            var timings = Object(entry, "timings");
            var ttfb = Number(timings, "wait") is { } wait && wait >= 0
                ? Duration(wait + Phase(timings, "blocked") + Phase(timings, "dns") + Phase(timings, "connect") + Phase(timings, "send"))
                : null;
            input.Add(new RequestInfo
            {
                Sequence = sequence, Generation = input.Generation, Time = time, Method = method, Url = url,
                Authority = TrafficAuthority.Parse(url), Protocol = Text(request, "httpVersion") ?? "",
                ResponseProtocol = Text(response, "httpVersion") ?? "", ReasonPhrase = Text(response, "statusText") ?? "",
                StatusCode = statusCode, Status = statusCode > 0 ? "Completed" : "Failed", IsActive = false,
                Ttfb = ttfb, Duration = duration, ResponseStartedAt = Add(time, ttfb), CompletedAt = Add(time, duration),
                RequestHeaders = requestHeaders, ResponseHeaders = responseHeaders, RequestPayload = requestBody, ResponsePayload = responseBody
            });
        }
    }

    private static ImmutableArray<KeyValuePair<string, string>> ReadHeaders(JsonElement message)
    {
        var headers = Property(message, "headers");
        if (headers.ValueKind == JsonValueKind.Undefined) return [];
        if (headers.ValueKind != JsonValueKind.Array) throw InvalidHar();
        if (headers.GetArrayLength() > MaxHeaders)
            throw new InvalidDataException("A HAR request or response contains too many headers.");
        var result = ImmutableArray.CreateBuilder<KeyValuePair<string, string>>(headers.GetArrayLength());
        foreach (var header in headers.EnumerateArray())
            result.Add(new(Text(header, "name") ?? throw InvalidHar(), Text(header, "value") ?? throw InvalidHar()));
        return result.MoveToImmutable();
    }

    private static ValueTask<CapturedBody> StoreBodyAsync(TrafficFileInput input, long sequence, bool response,
        ImmutableArray<KeyValuePair<string, string>> headers, string? mimeType, long? wireLength, long? contentLength,
        string? text, string? encoding, bool knownOmission, CancellationToken cancellationToken)
    {
        string? contentEncoding = null;
        StringBuilder? encodings = null;
        foreach (var header in headers)
        {
            if (string.IsNullOrEmpty(mimeType) && header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                mimeType = header.Value;
            if (!header.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
            if (contentEncoding == null) contentEncoding = header.Value;
            else (encodings ??= new StringBuilder(contentEncoding)).Append(',').Append(header.Value);
        }
        contentEncoding = encodings?.ToString() ?? contentEncoding;
        var body = new CapturedBody { DeclaredBytes = wireLength, ContentType = mimeType, ContentEncoding = contentEncoding };
        if (text == null)
        {
            if (wireLength > 0 || contentLength > 0 || knownOmission) body = body with { State = BodyState.Omitted };
            return input.StoreBodyAsync(sequence, response, body, null, cancellationToken);
        }

        var wireEncoded = !string.IsNullOrWhiteSpace(contentEncoding) &&
            !contentEncoding.Trim().Equals("identity", StringComparison.OrdinalIgnoreCase);
        byte[]? bytes = null;
        var state = BodyState.Omitted;
        if (encoding?.Equals("base64", StringComparison.OrdinalIgnoreCase) == true)
        {
            bytes = DecodeBase64(text, out state);
            // HAR may contain the decoded response even though the headers describe a compressed wire body.
            if (wireEncoded && bytes != null && wireLength != bytes.Length)
            {
                bytes = null;
                state = BodyState.Omitted;
            }
        }
        else if (string.IsNullOrEmpty(encoding) && !wireEncoded)
        {
            bytes = EncodeText(text, mimeType, out state);
        }
        return input.StoreBodyAsync(sequence, response, body with { State = state }, bytes, cancellationToken);
    }

    private static byte[]? DecodeBase64(string text, out BodyState state)
    {
        state = BodyState.QuotaExceeded;
        if (text.Length > (BodyCaptureOptions.WireSafetyLimit + 2) / 3 * 4) return null;
        var length = 0;
        var padding = 0;
        foreach (var character in text)
        {
            if (character is ' ' or '\t' or '\r' or '\n') continue;
            length++;
            if (character == '=') padding++;
        }
        state = BodyState.ReadError;
        if (length % 4 != 0 || padding > 2 || (padding > 0 && length < 4)) return null;
        var bytesLength = length / 4 * 3 - padding;
        if (bytesLength > BodyCaptureOptions.WireSafetyLimit)
        {
            state = BodyState.QuotaExceeded;
            return null;
        }
        var bytes = GC.AllocateUninitializedArray<byte>(bytesLength);
        return Convert.TryFromBase64Chars(text.AsSpan(), bytes, out var written) && written == bytesLength ? bytes : null;
    }

    private static byte[]? EncodeText(string text, string? mimeType, out BodyState state)
    {
        state = BodyState.Omitted;
        try
        {
            var encoding = MediaTypeHeaderValue.TryParse(mimeType, out var mediaType) &&
                mediaType.CharSet?.Trim('"') is { Length: > 0 } charset
                    ? Encoding.GetEncoding(charset, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                    : StrictUtf8;
            var length = encoding.GetByteCount(text);
            if (length > BodyCaptureOptions.WireSafetyLimit)
            {
                state = BodyState.QuotaExceeded;
                return null;
            }
            return encoding.GetBytes(text);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static JsonElement Property(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Undefined) return default;
        if (element.ValueKind != JsonValueKind.Object) throw InvalidHar();
        return element.TryGetProperty(name, out var property) ? property : default;
    }

    private static JsonElement Object(JsonElement element, string name, bool required = false)
    {
        var value = Property(element, name);
        if (value.ValueKind == JsonValueKind.Object) return value;
        if (!required && value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return default;
        throw InvalidHar();
    }

    private static string? Text(JsonElement element, string name)
    {
        var value = Property(element, name);
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (value.ValueKind != JsonValueKind.String) throw InvalidHar();
        return value.GetString();
    }

    private static long? Size(JsonElement element, string name)
    {
        var value = Property(element, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var size) && size >= 0 ? size : null;
    }

    private static double? Number(JsonElement element, string name)
    {
        var value = Property(element, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number : null;
    }

    private static double Phase(JsonElement timings, string name) => Number(timings, name) is { } value && value > 0 ? value : 0;
    private static TimeSpan? Duration(double? ms) => ms is >= 0 and <= 31_536_000_000 ? TimeSpan.FromMilliseconds(ms.Value) : null;
    private static DateTime? Add(DateTime time, TimeSpan? duration) =>
        duration is { } value && DateTime.MaxValue.Ticks - time.Ticks >= value.Ticks ? time + value : null;

    private static InvalidDataException InvalidHar() => new("Invalid HAR 1.1 or 1.2 data.");
    private static InvalidDataException TooLarge() => new("The HAR exceeds the 32 MiB import limit.");

    private sealed class HarReadStream(Stream source) : Stream
    {
        private long _remaining = MaxFileBytes;
        public override bool CanRead => source.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer) => Count(source.Read(buffer[..Allowed(buffer.Length)]));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await source.ReadAsync(buffer[..Allowed(buffer.Length)], cancellationToken).ConfigureAwait(false));

        // Probe one byte beyond the cap to distinguish a complete file at the limit from truncated input.
        private int Allowed(int requested) => (int)Math.Min(requested, _remaining + 1);
        private int Count(int read)
        {
            _remaining -= read;
            if (_remaining < 0) throw TooLarge();
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
