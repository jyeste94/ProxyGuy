using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using ProxyGuy.Models;

namespace ProxyGuy.Services;

public sealed class RuleManager
{
    public const int MaxLocalFileBytes = 16 * 1024 * 1024;
    public static RuleManager Instance { get; } = new();

    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
        "Proxy-Connection", "TE", "Trailer", "Transfer-Encoding", "Upgrade", "HTTP2-Settings",
        "Proxy-Authentication-Info", "Content-Length", "Content-Type"
    };

    private sealed record Entry(MapLocalRule Rule, string[]? WildcardParts = null);

    private sealed class Snapshot(Entry[] entries)
    {
        public Entry[] Entries { get; } = entries;
        public IReadOnlyList<MapLocalRule> Rules { get; } =
            Array.AsReadOnly(Array.ConvertAll(entries, static entry => entry.Rule));
    }

    private readonly object _gate = new();
    private Snapshot _snapshot = new([]);

    private RuleManager() { }

    public event EventHandler? RulesChanged;

    public IReadOnlyList<MapLocalRule> GetSnapshot() => Volatile.Read(ref _snapshot).Rules;

    public MapLocalRule? GetMatch(string url, string method)
    {
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(method))
            return null;

        foreach (var entry in Volatile.Read(ref _snapshot).Entries)
        {
            var rule = entry.Rule;
            if (rule.IsEnabled && rule.ValidationError is null &&
                (rule.Method == "*" || rule.Method == method) &&
                (entry.WildcardParts is { } parts
                    ? MatchesWildcard(parts, url)
                    : url.Contains(rule.UrlPattern, StringComparison.OrdinalIgnoreCase)))
                return rule;
        }

        return null;
    }

    public void AddRule(MapLocalRule rule)
    {
        var entry = Prepare(rule);
        ValidateLocalFile(entry.Rule.LocalFilePath);

        lock (_gate)
            Publish(_snapshot.Entries.Append(entry));

        RulesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ReplaceRules(IEnumerable<MapLocalRule> rules)
    {
        // A file may not be accessible at startup. Validate the settings now, and
        // recheck the actual file each time it is opened to serve a response.
        var entries = rules.OfType<MapLocalRule>().Select(PrepareSavedRule).ToArray();
        lock (_gate)
            Publish(entries);

        RulesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RemoveRule(MapLocalRule rule) => ChangeRule(rule, remove: true);

    public void ToggleRule(MapLocalRule rule) => ChangeRule(rule, remove: false);

    private void ChangeRule(MapLocalRule rule, bool remove)
    {
        lock (_gate)
        {
            var entries = _snapshot.Entries;
            var index = Array.FindIndex(entries, entry => ReferenceEquals(entry.Rule, rule));
            if (index < 0 && !string.IsNullOrEmpty(rule.Id))
                index = Array.FindIndex(entries, entry => entry.Rule.Id == rule.Id);
            if (index < 0)
                return;

            if (remove)
            {
                var remaining = new Entry[entries.Length - 1];
                Array.Copy(entries, 0, remaining, 0, index);
                Array.Copy(entries, index + 1, remaining, index, remaining.Length - index);
                Volatile.Write(ref _snapshot, new Snapshot(remaining));
            }
            else
            {
                var updated = (Entry[])entries.Clone();
                var current = updated[index].Rule;
                updated[index] = updated[index] with { Rule = current with { IsEnabled = !current.IsEnabled } };
                Volatile.Write(ref _snapshot, new Snapshot(updated));
            }
        }

        RulesChanged?.Invoke(this, EventArgs.Empty);
    }

    // OrderByDescending is stable, so the earlier rule wins equal-priority ties.
    private void Publish(IEnumerable<Entry> entries) =>
        Volatile.Write(ref _snapshot, new Snapshot(entries.OrderByDescending(entry => entry.Rule.Priority).ToArray()));

    private static Entry PrepareSavedRule(MapLocalRule rule)
    {
        try
        {
            return Prepare(rule);
        }
        catch (FormatException ex)
        {
            return new Entry(rule with { ValidationError = ex.Message });
        }
    }

    private static Entry Prepare(MapLocalRule rule)
    {
        if (string.IsNullOrWhiteSpace(rule.UrlPattern))
            throw new FormatException("Enter a URL pattern.");
        if (rule.StatusCode is < 200 or > 599)
            throw new FormatException("Enter a final HTTP status between 200 and 599.");

        var pattern = rule.UrlPattern.Trim();
        var path = NormalizeLocalPath(rule.LocalFilePath);
        var method = string.IsNullOrWhiteSpace(rule.Method) ? "*" : rule.Method.Trim();
        if (!IsToken(method))
            throw new FormatException("Enter a valid HTTP method, or leave it blank to match any method.");

        var contentTypeOverride = rule.ContentTypeOverride ?? string.Empty;
        var contentType = InferContentType(path);
        if (contentTypeOverride.Length > 0)
        {
            if (!IsFieldValue(contentTypeOverride))
                throw new FormatException("Enter a valid Content-Type, or leave it blank to infer it from the file.");

            contentTypeOverride = contentTypeOverride.Trim(' ', '\t');
            if (contentTypeOverride.Length > 0)
            {
                if (!MediaTypeHeaderValue.TryParse(contentTypeOverride, out var parsed) ||
                    parsed.MediaType is not { } mediaType || mediaType.Contains('*'))
                    throw new FormatException("Enter a concrete Content-Type, such as application/json.");
                contentType = parsed.ToString();
            }
        }

        var responseHeadersText = rule.ResponseHeadersText ?? string.Empty;
        var headers = ParseHeaders(responseHeadersText);
        return new Entry(rule with
        {
            UrlPattern = pattern,
            LocalFilePath = path,
            Method = method,
            ContentTypeOverride = contentTypeOverride,
            ContentType = contentType,
            ResponseHeadersText = responseHeadersText,
            ResponseHeaders = headers,
            ValidationError = null
        }, pattern.Contains('*') ? pattern.Split('*') : null);
    }

    private static bool MatchesWildcard(string[] parts, ReadOnlySpan<char> url)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var first = parts[0];
        var last = parts[^1];
        if (url.Length < first.Length + last.Length ||
            !url.StartsWith(first, comparison) || !url.EndsWith(last, comparison))
            return false;

        url = url[first.Length..(url.Length - last.Length)];
        for (var i = 1; i < parts.Length - 1; i++)
        {
            var part = parts[i];
            if (part.Length == 0)
                continue;

            var offset = url.IndexOf(part, comparison);
            if (offset < 0)
                return false;
            url = url[(offset + part.Length)..];
        }

        return true;
    }

    private static IReadOnlyList<KeyValuePair<string, string>> ParseHeaders(string text)
    {
        if (text.Length == 0)
            return Array.Empty<KeyValuePair<string, string>>();

        for (var i = text.IndexOf('\r'); i >= 0; i = text.IndexOf('\r', i + 1))
        {
            if (i == text.Length - 1 || text[i + 1] != '\n')
                throw new FormatException("Separate response headers with line breaks; a bare carriage return is not valid.");
        }

        var headers = new List<KeyValuePair<string, string>>();
        using var reader = new StringReader(text);
        for (var lineNumber = 1; reader.ReadLine() is { } line; lineNumber++)
        {
            if (line.AsSpan().Trim(" \t").IsEmpty)
                continue;

            var colon = line.IndexOf(':');
            if (colon <= 0 || !IsToken(line.AsSpan(0, colon)) || !IsFieldValue(line.AsSpan(colon + 1)))
                throw new FormatException($"Header line {lineNumber} must have a valid HTTP name and value: Name: value.");

            var name = line[..colon];
            if (ReservedHeaders.Contains(name))
                throw new FormatException($"Header line {lineNumber}: {name} is managed by the proxy.");

            headers.Add(new(name, line[(colon + 1)..].Trim(' ', '\t')));
        }

        return headers.AsReadOnly();
    }

    private static bool IsToken(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
            return false;

        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && !"!#$%&'*+-.^_`|~".Contains(c))
                return false;
        }

        return true;
    }

    private static bool IsFieldValue(ReadOnlySpan<char> value)
    {
        foreach (var c in value)
        {
            if (c != '\t' && (c < ' ' || c == '\x7f' || c > '\xff'))
                return false;
        }

        return true;
    }

    private static string InferContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".json" or ".map" => "application/json",
        ".xml" => "application/xml",
        ".txt" or ".log" => "text/plain",
        ".csv" => "text/csv",
        ".md" => "text/markdown",
        ".html" or ".htm" => "text/html",
        ".css" => "text/css",
        ".js" or ".mjs" => "text/javascript",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".avif" => "image/avif",
        ".ico" => "image/x-icon",
        ".pdf" => "application/pdf",
        ".zip" => "application/zip",
        ".wasm" => "application/wasm",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        ".mp3" => "audio/mpeg",
        ".mp4" => "video/mp4",
        _ => "application/octet-stream"
    };

    private static string NormalizeLocalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new FormatException("Select a local file or enter its absolute path.");

        try
        {
            var fullPath = Path.GetFullPath(path);
            if (OperatingSystem.IsWindows() && fullPath.StartsWith(@"\\", StringComparison.Ordinal))
                throw new FormatException("Use a local file, not a Windows network or device path.");
            return fullPath;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FormatException($"Invalid local file path: {ex.Message}", ex);
        }
    }

    public static void ValidateLocalFile(string path)
    {
        using var file = OpenLocalFile(path, FileOptions.None);
        GetBoundedLength(file);
    }

    public static async Task<byte[]> ReadLocalFileAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var file = OpenLocalFile(path, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var bytes = new byte[GetBoundedLength(file)];
        await file.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (GetBoundedLength(file) != bytes.Length)
            throw new IOException("The Map Local file changed size while it was being read.");
        return bytes;
    }

    private static FileStream OpenLocalFile(string path, FileOptions options) =>
        new(NormalizeLocalPath(path), FileMode.Open, FileAccess.Read, FileShare.Read, 1, options);

    private static int GetBoundedLength(FileStream file)
    {
        if (!file.CanSeek)
            throw new IOException("Map Local requires a seekable local file.");
        var length = file.Length;
        if (length > MaxLocalFileBytes)
            throw new IOException($"The Map Local file exceeds {MaxLocalFileBytes / (1024 * 1024)} MiB.");
        return (int)length;
    }
}
