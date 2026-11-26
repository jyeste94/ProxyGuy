using System.Globalization;
using System.Text;
using System.Text.Json;
using ProxyGuy.Models;

namespace ProxyGuy.Helpers;

internal static class InspectorFormatting
{
    public const int HexPreviewBytes = 4 * 1024;
    private const int PrettyLimit = 64 * 1024;
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    internal static string RequestTarget(RequestInfo info)
    {
        if (!info.Method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(info.Authority.Host))
            return info.Authority.Path ?? info.Url;
        if (info.Authority.Port.HasValue) return info.Authority.Key;

        // Host grouping drops default ports, but a reconstructed CONNECT target is authority:port.
        return Uri.TryCreate(info.Url, UriKind.Absolute, out var uri) && uri.Port >= 0
            ? $"{info.Authority.Key}:{uri.Port.ToString(CultureInfo.InvariantCulture)}"
            : info.Authority.Key;
    }

    internal static string RawHead(RequestInfo info, bool response)
    {
        if (response && info.StatusCode == 0) return "";

        var head = new StringBuilder();
        if (response)
        {
            if (!string.IsNullOrEmpty(info.ResponseProtocol)) head.Append(info.ResponseProtocol).Append(' ');
            head.Append(info.StatusCode.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(info.ReasonPhrase)) head.Append(' ').Append(info.ReasonPhrase);
        }
        else
        {
            head.Append(info.Method).Append(' ').Append(RequestTarget(info));
            if (!string.IsNullOrEmpty(info.Protocol)) head.Append(' ').Append(info.Protocol);
        }
        head.Append("\r\n");

        foreach (var header in response ? info.ResponseHeaders : info.RequestHeaders)
            head.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
        return head.Append("\r\n").ToString();
    }

    internal static IEnumerable<KeyValuePair<string, string>> Cookies(IEnumerable<KeyValuePair<string, string>> headers, bool response)
    {
        var name = response ? "Set-Cookie" : "Cookie";
        foreach (var header in headers)
        {
            if (!header.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (response)
            {
                // Each Set-Cookie header is separate; Expires can contain a comma. Keep attributes visible.
                var equals = header.Value.IndexOf('=');
                var delimiter = header.Value.IndexOf(';');
                if (equals > 0 && (delimiter < 0 || equals < delimiter))
                    yield return new(header.Value[..equals].Trim(), header.Value[(equals + 1)..].Trim());
            }
            else
            {
                foreach (var pair in header.Value.Split(';'))
                {
                    var equals = pair.IndexOf('=');
                    if (equals > 0) yield return new(pair[..equals].Trim(), pair[(equals + 1)..].Trim());
                }
            }
        }
    }

    internal static bool TryPrettyJson(string text, CapturedBody body, out string formatted)
    {
        formatted = text;
        if (text.Length > PrettyLimit) return false;
        var content = text.AsSpan().TrimStart();
        if (content.IsEmpty || (content[0] is not ('{' or '[') &&
            body.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)) return false;

        try
        {
            using var json = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 24 });
            var indented = JsonSerializer.Serialize(json.RootElement, IndentedJson);
            if (indented.Length > PrettyLimit) return false;
            formatted = indented;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static string Hex(ReadOnlySpan<byte> bytes)
    {
        const string digits = "0123456789ABCDEF";
        const int columns = 16;
        var output = new StringBuilder(((bytes.Length + columns - 1) / columns) * 75);
        Span<char> address = stackalloc char[8];
        for (var offset = 0; offset < bytes.Length; offset += columns)
        {
            if (offset > 0) output.Append('\n');
            offset.TryFormat(address, out var addressLength, "X8", CultureInfo.InvariantCulture);
            output.Append(address[..addressLength]).Append("  ");
            var count = Math.Min(columns, bytes.Length - offset);
            for (var i = 0; i < columns; i++)
            {
                if (i < count)
                {
                    var value = bytes[offset + i];
                    output.Append(digits[value >> 4]).Append(digits[value & 0xF]).Append(' ');
                }
                else output.Append("   ");
            }
            output.Append(" |");
            foreach (var value in bytes.Slice(offset, count))
                output.Append(value is >= 32 and <= 126 ? (char)value : '.');
            output.Append('|');
        }
        return output.ToString();
    }
}
