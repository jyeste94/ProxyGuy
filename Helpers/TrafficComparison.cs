using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace ProxyGuy.Helpers;

internal static class TrafficComparison
{
    internal const int MaxTextLength = 512 * 1024;
    private const int MaxLines = 8192;
    private const int MaxMatrixCells = 1_000_000;
    internal const int MaxIgnoreLength = 4096;

    internal enum Change { Same, Removed, Added }
    internal readonly record struct Line(Change Kind, ReadOnlyMemory<char> Text);
    internal sealed record LineDiff(IReadOnlyList<Line>? Lines, bool Equal, bool Coarse);

    internal static LineDiff CompareLines(string left, string right, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var before = SplitLines(left, cancellationToken);
        var after = SplitLines(right, cancellationToken);
        if (before is null || after is null)
            return new(null, string.Equals(left, right, StringComparison.Ordinal), true);

        var prefix = 0;
        while (prefix < before.Count && prefix < after.Count && Same(before[prefix], after[prefix])) prefix++;
        var suffix = 0;
        while (suffix < before.Count - prefix && suffix < after.Count - prefix &&
               Same(before[before.Count - suffix - 1], after[after.Count - suffix - 1])) suffix++;

        var removed = before.Count - prefix - suffix;
        var added = after.Count - prefix - suffix;
        var lines = new List<Line>(Math.Max(before.Count, after.Count));
        AddLines(lines, before, 0, prefix, Change.Same);
        var stride = added + 1;
        var cells = (removed + 1) * stride;
        var coarse = removed > 0 && added > 0 && cells > MaxMatrixCells;
        if (removed == 0 || added == 0 || coarse)
        {
            AddLines(lines, before, prefix, removed, Change.Removed);
            AddLines(lines, after, prefix, added, Change.Added);
        }
        else
        {
            // Intern changed lines once so a matrix cell never compares arbitrarily long strings.
            var ids = new Dictionary<ReadOnlyMemory<char>, int>(LineComparer.Instance);
            var a = Intern(before, prefix, removed, ids);
            var b = Intern(after, prefix, added, ids);
            var lcs = new int[cells];
            for (var i = removed - 1; i >= 0; i--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = i * stride;
                for (var j = added - 1; j >= 0; j--)
                    lcs[row + j] = a[i] == b[j] ? 1 + lcs[row + j + stride + 1] :
                        Math.Max(lcs[row + j + stride], lcs[row + j + 1]);
            }

            var oldLine = 0;
            var newLine = 0;
            while (oldLine < removed || newLine < added)
            {
                if (oldLine < removed && newLine < added && a[oldLine] == b[newLine])
                {
                    lines.Add(new(Change.Same, before[prefix + oldLine++]));
                    newLine++;
                }
                else if (oldLine < removed && (newLine == added ||
                         lcs[(oldLine + 1) * stride + newLine] >= lcs[oldLine * stride + newLine + 1]))
                    lines.Add(new(Change.Removed, before[prefix + oldLine++]));
                else
                    lines.Add(new(Change.Added, after[prefix + newLine++]));
            }
        }

        AddLines(lines, before, before.Count - suffix, suffix, Change.Same);
        cancellationToken.ThrowIfCancellationRequested();
        return new(lines, removed == 0 && added == 0, coarse);
    }

    private static List<ReadOnlyMemory<char>>? SplitLines(string text, CancellationToken token)
    {
        if (text.Length > MaxTextLength) return null;
        var lines = new List<ReadOnlyMemory<char>>();
        if (text.Length == 0) return lines;

        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            if (text[i] is not ('\r' or '\n')) continue;
            lines.Add(text.AsMemory(start, i - start));
            if (lines.Count == MaxLines) return null;
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            start = i + 1;
        }
        lines.Add(text.AsMemory(start));
        return lines;
    }

    private static void AddLines(List<Line> result, List<ReadOnlyMemory<char>> source, int start, int count, Change kind)
    {
        for (var i = 0; i < count; i++) result.Add(new(kind, source[start + i]));
    }

    private static int[] Intern(List<ReadOnlyMemory<char>> source, int start, int count,
        Dictionary<ReadOnlyMemory<char>, int> ids)
    {
        var result = new int[count];
        for (var i = 0; i < count; i++)
        {
            var text = source[start + i];
            if (!ids.TryGetValue(text, out var id)) ids.Add(text, id = ids.Count);
            result[i] = id;
        }
        return result;
    }

    private static bool Same(ReadOnlyMemory<char> left, ReadOnlyMemory<char> right) => left.Span.SequenceEqual(right.Span);

    private sealed class LineComparer : IEqualityComparer<ReadOnlyMemory<char>>
    {
        public static readonly LineComparer Instance = new();
        public bool Equals(ReadOnlyMemory<char> x, ReadOnlyMemory<char> y) => Same(x, y);
        public int GetHashCode(ReadOnlyMemory<char> value) => string.GetHashCode(value.Span, StringComparison.Ordinal);
    }

    internal sealed class IgnorePaths
    {
        private readonly Dictionary<string, IgnorePaths> _children = new(StringComparer.Ordinal);
        public bool IgnoreProperty { get; private set; }
        public bool HasChildren => _children.Count != 0;
        public IgnorePaths? Find(string name) => _children.GetValueOrDefault(name);

        internal static bool TryParse(string input, out IgnorePaths paths)
        {
            paths = new();
            if (input.Length > MaxIgnoreLength) return false;
            using var reader = new StringReader(input);
            while (reader.ReadLine() is { } pointer)
            {
                if (string.IsNullOrWhiteSpace(pointer)) continue;
                if (pointer[0] != '/') return false;
                var node = paths;
                foreach (var segment in pointer[1..].Split('/'))
                {
                    for (var i = 0; i < segment.Length; i++)
                        if (segment[i] == '~' && (++i == segment.Length || segment[i] is not ('0' or '1')))
                            return false;
                    var key = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                    if (!node._children.TryGetValue(key, out var child)) node._children.Add(key, child = new());
                    node = child;
                }
                node.IgnoreProperty = true;
            }
            return true;
        }
    }

    internal static bool TryNormalizeJson(string text, IgnorePaths paths, out string normalized,
        CancellationToken cancellationToken = default)
    {
        normalized = text;
        cancellationToken.ThrowIfCancellationRequested();
        if (text.Length > MaxTextLength) return false;
        try
        {
            using var document = JsonDocument.Parse(text);
            using var output = new MemoryStream();
            using var writer = new Utf8JsonWriter(output, new()
            {
                Indented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
            WriteValue(document.RootElement, paths, writer, cancellationToken);
            writer.Flush();
            normalized = Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or JsonOutputLimitException or InvalidOperationException)
        {
            // Invalid or oversized canonical JSON must be compared in the original text mode.
            return false;
        }
    }

    private static void WriteValue(JsonElement value, IgnorePaths? paths, Utf8JsonWriter writer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var properties = new List<(string Name, JsonElement Value, IgnorePaths? Path, int Order)>();
                foreach (var property in value.EnumerateObject())
                {
                    token.ThrowIfCancellationRequested();
                    var name = property.Name;
                    var path = paths?.Find(name);
                    if (path is not { IgnoreProperty: true }) properties.Add((name, property.Value, path, properties.Count));
                }
                properties.Sort(static (x, y) =>
                {
                    var compared = string.CompareOrdinal(x.Name, y.Name);
                    return compared != 0 ? compared : x.Order.CompareTo(y.Order);
                });
                foreach (var property in properties)
                {
                    writer.WritePropertyName(property.Name);
                    WriteValue(property.Value, property.Path, writer, token);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    var path = paths is { HasChildren: true }
                        ? paths.Find(index.ToString(System.Globalization.CultureInfo.InvariantCulture)) : null;
                    WriteValue(item, path, writer, token);
                    index++;
                }
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }

        if (writer.BytesCommitted + writer.BytesPending > MaxTextLength) throw new JsonOutputLimitException();
        if (writer.BytesPending >= 8192) writer.Flush();
    }

    private sealed class JsonOutputLimitException : Exception { }
}
