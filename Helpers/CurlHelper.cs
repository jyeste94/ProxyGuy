using System.Buffers;
using System.Globalization;
using System.Text;
using ProxyGuy.Models;

namespace ProxyGuy.Helpers;

public static class CurlHelper
{
    public static async Task<string> GenerateCurlAsync(RequestInfo requestInfo, CancellationToken cancellationToken = default)
    {
        RequestReplay.ValidateUrl(requestInfo.Url);
        cancellationToken.ThrowIfCancellationRequested();
        await using var source = RequestReplay.OpenCompleteBody(requestInfo);
        var body = source == null ? null :
            await RequestReplay.TryReadTextAsync(source, requestInfo.RequestPayload, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        // Large bodies exceed the per-argument limit on some shells. Feed them through stdin.
        var pipeBody = source != null && (body is null || body.Length > 32 * 1024);
        var command = new StringBuilder();
        if (source != null && body == null)
        {
            source.Position = 0;
            await AppendBinaryPipeAsync(command, source, cancellationToken).ConfigureAwait(false);
        }
        else if (body != null && pipeBody)
        {
            command.Append("printf '%s'");
            for (var start = 0; start < body.Length;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(4096, body.Length - start);
                if (start + count < body.Length && char.IsHighSurrogate(body[start + count - 1]))
                    count--;
                command.Append(" \\\n  ");
                AppendQuoted(command, body.AsSpan(start, count));
                start += count;
            }
            command.Append(" | \\\n");
        }
        command.Append("curl --globoff --proto '=http,https'");
        command.Append(" \\\n  --url ");
        AppendQuoted(command, requestInfo.Url);
        if (source == null && requestInfo.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
            command.Append(" \\\n  --head");
        else if (source != null || !requestInfo.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            command.Append(" \\\n  --request ");
            AppendQuoted(command, requestInfo.Method);
        }

        var hasContentType = false;
        var hasContentEncoding = false;
        foreach (var header in requestInfo.RequestHeaders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (RequestReplay.ShouldSkipHeader(header.Key))
                continue;
            command.Append(" \\\n  --header '");
            AppendEscaped(command, header.Key);
            command.Append(header.Value.Length == 0 ? ";" : ": ");
            AppendEscaped(command, header.Value);
            command.Append('\'');
            hasContentType |= header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase);
            hasContentEncoding |= header.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase);
        }
        if (source != null)
        {
            if (!hasContentType)
            {
                if (requestInfo.RequestPayload.ContentType is { Length: > 0 } contentType)
                {
                    command.Append(" \\\n  --header ");
                    AppendQuoted(command, $"Content-Type: {contentType}");
                }
                else command.Append(" \\\n  --header 'Content-Type:'");
            }
            if (!hasContentEncoding && requestInfo.RequestPayload.ContentEncoding is { Length: > 0 } contentEncoding)
            {
                command.Append(" \\\n  --header ");
                AppendQuoted(command, $"Content-Encoding: {contentEncoding}");
            }
            if (pipeBody)
                command.Append(" \\\n  --data-binary @-");
            else
            {
                command.Append(" \\\n  --data-raw ");
                AppendQuoted(command, body!);
            }
        }
        return command.ToString();
    }

    private static async Task AppendBinaryPipeAsync(StringBuilder command, Stream source, CancellationToken cancellationToken)
    {
        // The POSIX-shell command uses base64 -d to avoid encoding or NUL handling by the shell.
        // Each non-final piece encodes a multiple of three bytes so no chunk introduces padding.
        const int chunkBytes = 3072;
        var buffer = ArrayPool<byte>.Shared.Rent(chunkBytes);
        var chars = ArrayPool<char>.Shared.Rent(chunkBytes / 3 * 4);
        try
        {
            command.Append("printf '%s'");
            while (true)
            {
                var count = await source.ReadAtLeastAsync(buffer.AsMemory(0, chunkBytes), chunkBytes,
                    false, cancellationToken).ConfigureAwait(false);
                if (count == 0) break;
                Convert.TryToBase64Chars(buffer.AsSpan(0, count), chars, out var written);
                command.Append(" \\\n  '").Append(chars, 0, written).Append('\'');
                if (count < chunkBytes) break;
            }
            command.Append(" | base64 -d | \\\n");
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars, clearArray: true);
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static void AppendQuoted(StringBuilder command, ReadOnlySpan<char> value)
    {
        command.Append('\'');
        AppendEscaped(command, value);
        command.Append('\'');
    }

    private static void AppendEscaped(StringBuilder command, ReadOnlySpan<char> value)
    {
        int quote;
        while ((quote = value.IndexOf('\'')) >= 0)
        {
            command.Append(value[..quote]).Append("'\\''");
            value = value[(quote + 1)..];
        }
        command.Append(value);
    }
}

internal static class RequestReplay
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly HashSet<string> GeneratedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Connection", "Transfer-Encoding", "Accept-Encoding", "Proxy-Connection", "Proxy-Authorization"
    };

    internal static bool ShouldSkipHeader(string name) => GeneratedHeaders.Contains(name);

    internal static void ValidateUrl(string url)
    {
        foreach (var c in url)
            if (char.IsControl(c))
                throw new InvalidOperationException("The request URL contains invalid control characters.");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme is not ("http" or "https")) ||
            uri.Host.Length == 0)
            throw new InvalidOperationException("Only absolute HTTP and HTTPS requests can be exported for replay.");
    }

    internal static Stream? OpenCompleteBody(RequestInfo request)
    {
        var body = request.RequestPayload;
        if (!body.HasBody)
        {
            // A request can be observed before the capture callback has committed its body.
            if (request.RequestHeaders.Any(static header =>
                header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                (header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                 (!long.TryParse(header.Value.AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size != 0))))
                throw new InvalidOperationException("The request body has not been captured; replay would send incomplete data.");
            return null;
        }
        if (!body.IsAvailable || (body.DeclaredBytes ?? body.ObservedBytes ?? body.StoredBytes) != body.StoredBytes)
            throw new InvalidOperationException("The complete request body is not available; replay would send incomplete data.");

        try
        {
            var stream = BodyStorage.OpenRead(body);
            if (stream == null || stream.Length != body.StoredBytes)
            {
                stream?.Dispose();
                throw new InvalidOperationException("The captured request body is no longer available.");
            }
            return stream;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidOperationException("The captured request body is no longer available.", ex);
        }
    }

    internal static async Task<string?> LoadTextAsync(RequestInfo request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var stream = OpenCompleteBody(request);
        if (stream == null) return null;
        return await TryReadTextAsync(stream, request.RequestPayload, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The captured request body cannot be represented faithfully as UTF-8 text for replay.");
    }

    internal static async Task<string?> TryReadTextAsync(Stream stream, CapturedBody body, CancellationToken cancellationToken)
    {
        if (!BodyStorage.IsText(body) || !BodyStorage.IsIdentity(body.ContentEncoding)) return null;
        try
        {
            using var reader = new StreamReader(stream, StrictUtf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var text = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            return text.Contains('\0') ? null : text;
        }
        catch (DecoderFallbackException) { return null; }
    }
}
