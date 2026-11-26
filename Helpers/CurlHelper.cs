using System.Globalization;
using System.Text;
using ProxyGuy.Models;

namespace ProxyGuy.Helpers;

public static class CurlHelper
{
    public static async Task<string> GenerateCurlAsync(RequestInfo requestInfo, CancellationToken cancellationToken = default)
    {
        RequestReplay.ValidateUrl(requestInfo.Url);
        var body = await RequestReplay.LoadTextAsync(requestInfo, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        // Large bodies exceed the per-argument limit on some shells. Feed them through stdin.
        var pipeBody = body?.Length > 32 * 1024;
        var command = new StringBuilder();
        if (body != null && pipeBody)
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
        if (body == null && requestInfo.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
            command.Append(" \\\n  --head");
        else if (body != null || !requestInfo.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            command.Append(" \\\n  --request ");
            AppendQuoted(command, requestInfo.Method);
        }

        var hasContentType = false;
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
        }
        if (body != null)
        {
            if (!hasContentType)
                command.Append(" \\\n  --header 'Content-Type:'");
            if (pipeBody)
                command.Append(" \\\n  --data-binary @-");
            else
            {
                command.Append(" \\\n  --data-raw ");
                AppendQuoted(command, body);
            }
        }
        return command.ToString();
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

    internal static async Task<string?> LoadTextAsync(RequestInfo request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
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
        if (!body.IsAvailable || (body.DeclaredBytes.HasValue && body.DeclaredBytes != body.StoredBytes))
            throw new InvalidOperationException("The complete request body is not available; replay would send incomplete data.");
        if (!BodyStorage.IsText(body) || (!string.IsNullOrWhiteSpace(body.ContentEncoding) &&
            !string.Equals(body.ContentEncoding, "identity", StringComparison.OrdinalIgnoreCase)))
            throw BadReplayBody();

        try
        {
            await using var stream = BodyStorage.OpenRead(body);
            if (stream == null || stream.Length != body.StoredBytes)
                throw new InvalidOperationException("The captured request body is no longer available.");
            using var reader = new StreamReader(stream, StrictUtf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var text = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            if (text.Contains('\0'))
                throw BadReplayBody();
            return text;
        }
        catch (DecoderFallbackException)
        {
            throw BadReplayBody();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidOperationException("The captured request body is no longer available.", ex);
        }
    }

    private static InvalidOperationException BadReplayBody() =>
        new("The captured request body cannot be represented faithfully as UTF-8 text for replay.");
}
