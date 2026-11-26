using System.Buffers;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ProxyGuy.Models;
using ProxyGuy.Models.Har;

namespace ProxyGuy.Helpers;

public static class HarHelper
{
    private const int BatchBytes = 32 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static Task WriteAsync(Stream destination, IEnumerable<RequestInfo> requests,
        bool redact, CancellationToken cancellationToken = default) =>
        WriteAsync(destination, requests, redact, progress: null, cancellationToken);

    internal static async Task WriteAsync(Stream destination, IEnumerable<RequestInfo> requests,
        bool redact, Action<int>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite)
            throw new ArgumentException("The HAR destination must be writable.", nameof(destination));

        // An independent buffer gives us control of asynchronous writes. In particular, disposing
        // the JSON writer must not retry an output write after cancellation or a disk failure.
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteStartObject("log");
        writer.WriteString("version", "1.2");
        writer.WriteStartObject("creator");
        writer.WriteString("name", "ProxyGuy");
        writer.WriteString("version", "1.0");
        writer.WriteEndObject();
        writer.WriteStartArray("entries");
        var written = 0;
        var nextProgress = progress != null ? Environment.TickCount64 + 250 : long.MaxValue;
        foreach (var info in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = await CreateEntryAsync(info, redact, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            JsonSerializer.Serialize(writer, entry, HarJsonContext.Default.HarEntry);
            written++;
            if (buffer.WrittenCount + writer.BytesPending < BatchBytes)
                continue;

            writer.Flush();
            await destination.WriteAsync(buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
            buffer.ResetWrittenCount();
            if (progress != null && Environment.TickCount64 >= nextProgress)
            {
                progress(written);
                nextProgress = Environment.TickCount64 + 250;
            }
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndObject();
        cancellationToken.ThrowIfCancellationRequested();
        writer.Flush();
        await destination.WriteAsync(buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<HarEntry> CreateEntryAsync(RequestInfo info, bool redact, CancellationToken cancellationToken)
    {
        var duration = info.Duration?.TotalMilliseconds;
        var wait = info.Ttfb?.TotalMilliseconds ?? duration ?? 0;
        var receive = Math.Max(0, (duration ?? wait) - wait);
        return new HarEntry
        {
            StartedDateTime = info.Time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            Time = wait + receive,
            Request = await CreateRequestAsync(info, redact, cancellationToken).ConfigureAwait(false),
            Response = await CreateResponseAsync(info, redact, cancellationToken).ConfigureAwait(false),
            Timings = new HarTimings { Wait = wait, Receive = receive }
        };
    }

    private static async ValueTask<HarRequest> CreateRequestAsync(RequestInfo info, bool redact, CancellationToken cancellationToken)
    {
        var payload = info.RequestPayload;
        var request = new HarRequest
        {
            Method = info.Method,
            Url = redact ? RedactUrl(info.Url) : info.Url,
            HttpVersion = info.Protocol,
            BodySize = info.RequestSizeBytes
        };
        if (!redact)
        {
            if (Uri.TryCreate(info.Url, UriKind.Absolute, out var uri))
                foreach (var parameter in TrafficAuthority.ParseQuery(uri.Query))
                    request.QueryString.Add(new HarQueryParam { Name = parameter.Key, Value = parameter.Value });

            foreach (var header in info.RequestHeaders)
            {
                request.Headers.Add(new HarHeader { Name = header.Key, Value = header.Value });
                if (header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                    AddCookies(request.Cookies, header.Value.AsSpan());
            }
        }

        var (text, base64, comment) = await ReadBodyAsync(payload, redact, cancellationToken).ConfigureAwait(false);
        if (text != null)
            request.PostData = new HarPostData { MimeType = payload.ContentType ?? "text/plain", Text = text };
        request.BodyBase64 = base64;
        request.Comment = base64 == null ? comment : "Binary request bytes are in the _bodyBase64 extension.";
        return request;
    }

    private static async ValueTask<HarResponse> CreateResponseAsync(RequestInfo info, bool redact, CancellationToken cancellationToken)
    {
        var payload = info.ResponsePayload;
        var response = new HarResponse
        {
            Status = info.StatusCode,
            StatusText = redact ? "" : info.ReasonPhrase,
            HttpVersion = info.ResponseProtocol,
            BodySize = info.ResponseSizeBytes
        };
        if (!redact)
        {
            foreach (var header in info.ResponseHeaders)
            {
                response.Headers.Add(new HarHeader { Name = header.Key, Value = header.Value });
                if (header.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase))
                    AddSetCookie(response.Cookies, header.Value.AsSpan());
                else if (header.Key.Equals("Location", StringComparison.OrdinalIgnoreCase) && response.RedirectURL.Length == 0)
                    response.RedirectURL = header.Value;
            }
        }

        var (text, base64, comment) = await ReadBodyAsync(payload, redact, cancellationToken).ConfigureAwait(false);
        response.Content.Size = info.ResponseSizeBytes;
        response.Content.MimeType = redact ? "" : payload.ContentType ?? "";
        response.Content.Text = text ?? base64;
        response.Content.Encoding = base64 == null ? null : "base64";
        response.Content.Comment = comment;
        return response;
    }

    private static string RedactUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme is not ("http" or "https")) ||
            uri.Host.Length == 0)
            return "";

        return uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
    }

    private static void AddCookies(List<HarCookie> cookies, ReadOnlySpan<char> value)
    {
        int separator;
        while ((separator = value.IndexOf(';')) >= 0)
        {
            AddCookie(cookies, value[..separator]);
            value = value[(separator + 1)..];
        }
        AddCookie(cookies, value);
    }

    private static void AddSetCookie(List<HarCookie> cookies, ReadOnlySpan<char> value)
    {
        var separator = value.IndexOf(';');
        AddCookie(cookies, separator < 0 ? value : value[..separator]);
    }

    private static void AddCookie(List<HarCookie> cookies, ReadOnlySpan<char> value)
    {
        var separator = value.IndexOf('=');
        if (separator <= 0)
            return;
        var name = value[..separator].Trim();
        if (!name.IsEmpty)
            cookies.Add(new HarCookie { Name = name.ToString(), Value = value[(separator + 1)..].Trim().ToString() });
    }

    private static async ValueTask<(string? Text, string? Base64, string? Comment)> ReadBodyAsync(
        CapturedBody body, bool redact, CancellationToken cancellationToken)
    {
        if (!body.HasBody)
            return default;
        if (redact)
            return (null, null, "Body omitted by export privacy settings.");
        if (!body.IsAvailable)
            return (null, null, body.StateText);
        if (body.StoredBytes is not { } stored || (body.DeclaredBytes ?? body.ObservedBytes ?? stored) != stored)
            return (null, null, "The complete body was not captured.");

        if (body.InlineBytes is { } inline)
            return DescribeBody(body, inline, stored);
        if (body.State == BodyState.Empty)
            return DescribeBody(body, [], stored);

        const string noBytes = "Body is no longer retained.";
        try
        {
            await using var stream = BodyStorage.OpenRead(body);
            if (stream == null)
                return (null, null, noBytes);
            if (stream.Length != stored)
                return (null, null, "The complete body is no longer retained.");
            var bytes = ArrayPool<byte>.Shared.Rent(stored);
            try
            {
                await stream.ReadExactlyAsync(bytes.AsMemory(0, stored), cancellationToken).ConfigureAwait(false);
                return DescribeBody(body, bytes.AsSpan(0, stored), stored);
            }
            finally
            {
                bytes.AsSpan(0, stored).Clear();
                ArrayPool<byte>.Shared.Return(bytes);
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Snapshot metadata can outlive files evicted from the live session.
            return (null, null, noBytes);
        }
        catch (EndOfStreamException)
        {
            return (null, null, "The complete body is no longer retained.");
        }
    }

    private static (string? Text, string? Base64, string? Comment) DescribeBody(
        CapturedBody body, ReadOnlySpan<byte> bytes, int stored)
    {
        if (bytes.Length != stored)
            return (null, null, "The complete body is no longer retained.");

        var identity = BodyStorage.IsIdentity(body.ContentEncoding);
        if (stored <= (body.DecodedLimit ?? BodyCaptureOptions.DefaultMaxDecodedBytes) && identity &&
            !string.IsNullOrWhiteSpace(body.ContentType) && BodyStorage.IsText(body) &&
            TryRoundTripText(bytes, body.ContentType) is { } text)
            return (text, null, null);
        return (null, Convert.ToBase64String(bytes), identity ? null :
            "Base64 contains the original content-encoded payload bytes.");
    }

    private static string? TryRoundTripText(ReadOnlySpan<byte> bytes, string contentType)
    {
        try
        {
            var charset = MediaTypeHeaderValue.TryParse(contentType, out var media) ? media.CharSet?.Trim('"') : null;
            var encoding = charset == null || charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase)
                ? StrictUtf8
                : Encoding.GetEncoding(charset, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            var text = encoding.GetString(bytes);
            if (text.Contains('\0'))
                return null;
            // A successful strict UTF-8 decode already guarantees a byte-for-byte round trip.
            if (encoding.CodePage == 65001)
                return text;

            byte[]? rented = null;
            Span<byte> roundTrip = bytes.Length <= 512
                ? stackalloc byte[bytes.Length]
                : (rented = ArrayPool<byte>.Shared.Rent(bytes.Length)).AsSpan(0, bytes.Length);
            try
            {
                return encoding.GetBytes(text, roundTrip) == bytes.Length && bytes.SequenceEqual(roundTrip) ? text : null;
            }
            finally
            {
                if (rented != null)
                {
                    roundTrip.Clear();
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return null; }
    }
}
