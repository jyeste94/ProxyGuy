using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ProxyGuy.Models;
using ProxyGuy.Models.Har;

namespace ProxyGuy.Helpers;

public static class HarHelper
{
    public static async Task WriteAsync(Stream destination, IEnumerable<RequestInfo> requests,
        bool redact, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var writer = new Utf8JsonWriter(destination);
        writer.WriteStartObject();
        writer.WriteStartObject("log");
        writer.WriteString("version", "1.2");
        writer.WriteStartObject("creator");
        writer.WriteString("name", "ProxyGuy");
        writer.WriteString("version", "1.0");
        writer.WriteEndObject();
        writer.WriteStartArray("entries");
        foreach (var info in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = await CreateEntryAsync(info, redact, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            JsonSerializer.Serialize(writer, entry, HarJsonContext.Default.HarEntry);
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndObject();
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<HarEntry> CreateEntryAsync(RequestInfo info, bool redact, CancellationToken cancellationToken)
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

    private static async Task<HarRequest> CreateRequestAsync(RequestInfo info, bool redact, CancellationToken cancellationToken)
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
                    foreach (var cookie in header.Value.Split(';'))
                        AddCookie(request.Cookies, cookie.AsSpan());
            }
        }

        var (text, base64, comment) = await ReadBodyAsync(payload, redact, cancellationToken).ConfigureAwait(false);
        if (text != null)
            request.PostData = new HarPostData { MimeType = payload.ContentType ?? "text/plain", Text = text };
        request.BodyBase64 = base64;
        request.Comment = base64 == null ? comment : "Binary request bytes are in the _bodyBase64 extension.";
        return request;
    }

    private static async Task<HarResponse> CreateResponseAsync(RequestInfo info, bool redact, CancellationToken cancellationToken)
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

    private static async Task<(string? Text, string? Base64, string? Comment)> ReadBodyAsync(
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

        const string noBytes = "Body is no longer retained.";
        try
        {
            await using var stream = BodyStorage.OpenRead(body);
            if (stream == null)
                return (null, null, noBytes);
            if (stream.Length != stored)
                return (null, null, "The complete body is no longer retained.");
            var bytes = GC.AllocateUninitializedArray<byte>(stored);
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            if (stored <= (body.DecodedLimit ?? BodyCaptureOptions.DefaultMaxDecodedBytes) && BodyStorage.IsIdentity(body.ContentEncoding) &&
                !string.IsNullOrWhiteSpace(body.ContentType) && BodyStorage.IsText(body) &&
                TryRoundTripText(bytes, body.ContentType) is { } text)
                return (text, null, null);
            return (null, Convert.ToBase64String(bytes), BodyStorage.IsIdentity(body.ContentEncoding) ? null :
                "Base64 contains the original content-encoded payload bytes.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Snapshot metadata can outlive files evicted from the live session.
            return (null, null, noBytes);
        }
    }

    private static string? TryRoundTripText(byte[] bytes, string contentType)
    {
        try
        {
            var charset = MediaTypeHeaderValue.TryParse(contentType, out var media) ? media.CharSet?.Trim('"') : null;
            var encoding = Encoding.GetEncoding(charset ?? "utf-8", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            var text = encoding.GetString(bytes);
            return !text.Contains('\0') && bytes.AsSpan().SequenceEqual(encoding.GetBytes(text)) ? text : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return null; }
    }
}
