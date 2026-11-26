using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace ProxyGuy.Helpers;

public sealed record JsonTreeRow
{
    private const int DisplayLimit = 2048;

    internal JsonTreeRow(string name, JsonElement element, int depth, bool expanded)
    {
        Name = Clip(name);
        Element = element;
        Depth = depth;
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                CanExpand = element.EnumerateObject().MoveNext();
                Value = CanExpand ? "{…}" : "{}";
                break;
            case JsonValueKind.Array:
                var count = element.GetArrayLength();
                CanExpand = count != 0;
                Value = CanExpand ? $"[…] · {count:N0} items" : "[]";
                break;
            default:
                Value = Clip(element.GetRawText());
                break;
        }
        IsExpanded = CanExpand && expanded;
    }

    internal JsonTreeRow(JsonTreeCursor continuation, int depth)
    {
        Continuation = new(continuation);
        Depth = depth;
        Name = "Show more items";
        Value = "";
    }

    internal JsonElement Element { get; }
    internal JsonTreeResume? Continuation { get; }
    internal int Depth { get; }
    internal bool IsExpanded { get; init; }
    public string Name { get; }
    public string Value { get; }
    public double Indent => Math.Min(Depth, 10) * 10;
    internal bool CanExpand { get; }
    public bool HasAction => CanExpand || Continuation is not null;
    public string ActionText => Continuation is not null ? "+" : IsExpanded ? "▾" : "▸";
    public string ActionDescription => Continuation is not null ? Name : IsExpanded ? $"Collapse {Name}" : $"Expand {Name}";

    private static string Clip(string text) => text.Length <= DisplayLimit ? text :
        string.Concat(text.AsSpan(0, char.IsHighSurrogate(text[DisplayLimit - 1]) ? DisplayLimit - 1 : DisplayLimit), "…");
}

internal sealed class JsonTree
{
    internal const int PageSize = 48;
    internal const int ExpandAllNodeLimit = 4000;
    internal const int MaxDepth = 128;
    private static readonly JsonSerializerOptions ParseOptions = new() { MaxDepth = MaxDepth };
    private readonly VisibleRows _rows = [];
    private readonly JsonTreeRow _root;

    private JsonTree(JsonTreeRow root)
    {
        _root = root;
        _rows.Add(root);
    }

    internal IReadOnlyList<JsonTreeRow> Rows => _rows;
    internal bool ReachedExpandAllLimit { get; private set; }

    internal static JsonTree? Parse(string text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            // The JsonElement converter owns its backing data; cursors can safely outlive a cancelled pane.
            var root = JsonSerializer.Deserialize<JsonElement>(text, ParseOptions);
            token.ThrowIfCancellationRequested();
            return new(new JsonTreeRow("$", root, 0, expanded: false));
        }
        catch (JsonException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    internal static List<JsonTreeRow> ReadPage(JsonTreeRow row, CancellationToken token)
    {
        var cursor = row.Continuation?.Cursor ?? new JsonTreeCursor(row.Element);
        var depth = row.Continuation is null ? row.Depth + 1 : row.Depth;
        List<JsonTreeRow> page = [];
        while (page.Count < PageSize)
        {
            token.ThrowIfCancellationRequested();
            if (cursor.Read(depth) is not { } child) return page;
            page.Add(child);
        }
        if (cursor.HasNext) page.Add(new(cursor, depth));
        return page;
    }

    internal (List<JsonTreeRow> Rows, bool Limited) ExpandAll(CancellationToken token)
    {
        List<JsonTreeRow> rows = [];
        var remaining = ExpandAllNodeLimit;
        var root = _root.CanExpand ? _root with { IsExpanded = true } : _root;
        var complete = AppendExpanded(root, rows, ref remaining, token);
        return (rows, !complete);
    }

    private static bool AppendExpanded(JsonTreeRow row, List<JsonTreeRow> rows, ref int remaining, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        remaining--;
        rows.Add(row);
        if (!row.IsExpanded) return !row.CanExpand;

        var complete = true;
        var cursor = new JsonTreeCursor(row.Element);
        while (remaining > 0 && cursor.Read(row.Depth + 1, expanded: remaining > 1) is { } child)
            complete &= AppendExpanded(child, rows, ref remaining, token);
        if (!cursor.HasNext) return complete;
        rows.Add(new(cursor, row.Depth + 1));
        return false;
    }

    internal int IndexOf(JsonTreeRow row)
    {
        for (var i = 0; i < _rows.Count; i++)
            if (ReferenceEquals(row, _rows[i])) return i;
        return -1;
    }

    internal void ApplyPage(int index, List<JsonTreeRow> page)
    {
        var row = _rows[index];
        if (row.Continuation is not null) _rows.RemoveAt(index);
        else _rows[index++] = row with { IsExpanded = true };
        foreach (var child in page) _rows.Insert(index++, child);
    }

    internal JsonTreeRow Collapse(int index)
    {
        if (index == 0) ReachedExpandAllLimit = false;
        var row = _rows[index] with { IsExpanded = false };
        var end = index + 1;
        while (end < _rows.Count && _rows[end].Depth > row.Depth) end++;
        if (end - index > PageSize + 1) _rows.CollapseRange(index, end, row);
        else
        {
            _rows[index] = row;
            while (--end > index) _rows.RemoveAt(end);
        }
        return row;
    }

    internal void ApplyExpanded((List<JsonTreeRow> Rows, bool Limited) expansion)
    {
        ReachedExpandAllLimit = expansion.Limited;
        _rows.ReplaceWith(expansion.Rows);
    }

    internal void CollapseAll()
    {
        ReachedExpandAllLimit = false;
        _rows.ReplaceWith([_root]);
    }

    private sealed class VisibleRows : ObservableCollection<JsonTreeRow>
    {
        private static readonly NotifyCollectionChangedEventArgs Reset = new(NotifyCollectionChangedAction.Reset);

        public void ReplaceWith(IReadOnlyList<JsonTreeRow> rows)
        {
            Items.Clear();
            if (Items is List<JsonTreeRow> list) list.AddRange(rows);
            else foreach (var row in rows) Items.Add(row);
            NotifyReset();
        }

        public void CollapseRange(int start, int end, JsonTreeRow row)
        {
            Items[start] = row;
            // Large subtrees should not dispatch thousands of per-item native collection changes.
            if (Items is List<JsonTreeRow> list) list.RemoveRange(start + 1, end - start - 1);
            else while (--end > start) Items.RemoveAt(end);
            NotifyReset();
        }

        private void NotifyReset()
        {
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(Reset);
        }
    }
}

// Only continuation rows need a cursor; ordinary rows should not carry both enumerators.
internal sealed class JsonTreeResume(JsonTreeCursor cursor)
{
    internal JsonTreeCursor Cursor { get; } = cursor;
}

internal struct JsonTreeCursor
{
    private static readonly JsonSerializerOptions NameOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private JsonElement.ObjectEnumerator _properties;
    private JsonElement.ArrayEnumerator _items;
    private int _arrayIndex;

    internal JsonTreeCursor(JsonElement container)
    {
        if (container.ValueKind == JsonValueKind.Array) _items = container.EnumerateArray();
        else
        {
            _properties = container.EnumerateObject();
            _arrayIndex = -1;
        }
    }

    internal readonly bool HasNext
    {
        get
        {
            var copy = this;
            return copy._arrayIndex >= 0 ? copy._items.MoveNext() : copy._properties.MoveNext();
        }
    }

    internal JsonTreeRow? Read(int depth, bool expanded = false)
    {
        if (_arrayIndex >= 0)
            return _items.MoveNext()
                ? new(string.Create(CultureInfo.InvariantCulture, $"[{_arrayIndex++}]"), _items.Current, depth, expanded)
                : null;
        if (!_properties.MoveNext()) return null;
        var property = _properties.Current;
        return new(PropertyLabel(property), property.Value, depth, expanded);
    }

    private static string PropertyLabel(JsonProperty property)
    {
        try
        {
            return JsonSerializer.Serialize(property.Name, NameOptions);
        }
        catch (InvalidOperationException)
        {
            // JSON's grammar permits an escaped lone surrogate, which cannot be decoded as a name.
            var raw = property.ToString();
            for (var i = 1; i < raw.Length; i++)
            {
                if (raw[i] == '\\') i++;
                else if (raw[i] == '"') return raw[..(i + 1)];
            }
            throw;
        }
    }
}
