using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ProxyGuy.Helpers;
using ProxyGuy.Models;

namespace ProxyGuy.Services;

internal sealed class TrafficFilter
{
    private readonly Clause[][] _groups;
    private readonly record struct Clause(Predicate<RequestInfo>? Metadata, Predicate<string?>? Body, int Sides,
        bool Negated, int MethodSlot = -1)
    {
        public async ValueTask<bool> MatchBodyAsync(RequestInfo row, CancellationToken stop)
        {
            if (Body == null) return true;
            bool? request = (Sides & 1) != 0 ? await ReadAsync(row.RequestPayload, stop).ConfigureAwait(false) : false;
            if (request == true) return !Negated;
            bool? response = (Sides & 2) != 0 ? await ReadAsync(row.ResponsePayload, stop).ConfigureAwait(false) : false;
            return Negated ? request == false && response == false : response == true;
        }

        private async ValueTask<bool?> ReadAsync(CapturedBody payload, CancellationToken stop)
        {
            if (!payload.HasBody) return false;
            if (!payload.HasStoredBytes || !BodyStorage.IsText(payload)) return null;
            try
            {
                var preview = await BodyStorage.LoadTextPreviewAsync(payload, stop).ConfigureAwait(false);
                return Body!(preview.Text) ? true : preview.IsTruncated ? null : false;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }
    private readonly string? _domain;
    private readonly string _source;
    private readonly string? _method;
    private readonly string? _status;
    private readonly string _contentType;
    private readonly TimeSpan? _age;
    private readonly bool _today;
    private readonly long? _minSize;
    private readonly long? _maxSize;
    private readonly IReadOnlySet<string>? _excluded;
    private readonly UrlScope? _structure;

    internal TrafficFilter(string? domain, string source, string? method, string? status, string query, bool regex,
        string contentType, string timeRange, string minSize, string maxSize, IReadOnlySet<string>? excluded = null, UrlScope? structure = null)
    {
        _domain = domain;
        _excluded = excluded;
        _structure = structure;
        _source = source;
        _method = method;
        _status = status;
        _contentType = contentType;
        _age = timeRange switch { "Last 5m" => TimeSpan.FromMinutes(5), "Last 15m" => TimeSpan.FromMinutes(15), "Last 1h" => TimeSpan.FromHours(1), _ => null };
        _today = timeRange == "Today";
        _minSize = ParseSizeBound(minSize);
        _maxSize = ParseSizeBound(maxSize);
        if (query.Length > 4096) throw new FormatException("Search is limited to 4,096 characters.");
        _groups = regex && !string.IsNullOrWhiteSpace(query)
            ? [[new Clause(Text(r => r.Url, query, "regex"), null, 0, false)]] : Parse(query);
        ReadsBodies = _groups.Any(group => group.Any(clause => clause.Body != null));
        RequiredMethod = TrafficSession.MethodSlot(method);
        if (RequiredMethod < 0 && _groups.Length == 1)
            foreach (var clause in _groups[0])
                if (clause.MethodSlot >= 0)
                {
                    RequiredMethod = clause.MethodSlot;
                    break;
                }
    }

    internal bool IsTimeRelative => _age.HasValue || _today;
    internal bool ReadsBodies { get; }
    internal int RequiredMethod { get; }
    internal bool MatchesEverything => _domain is null && _source == "All Traffic" &&
        (_method is null or "All") && (_status is null or "All") && _contentType.Length == 0 &&
        !IsTimeRelative && !_minSize.HasValue && !_maxSize.HasValue && _groups.Length == 0 &&
        _excluded is null && _structure is null;

    private bool MatchesFastFilters(RequestInfo item, DateTime now)
    {
        if (_domain != null && item.Domain != _domain ||
            _method is not (null or "All") && !item.Method.Equals(_method, StringComparison.OrdinalIgnoreCase) ||
            _status is not (null or "All") && !StatusMatches(item, _status) ||
            _contentType.Length != 0 && !Contains(item.ResponsePayload.ContentType, _contentType) ||
            _age.HasValue && now - item.Time > _age.Value ||
            _today && item.Time < now.ToLocalTime().Date.ToUniversalTime() ||
            _minSize.HasValue && item.ResponseSizeBytes < _minSize.Value ||
            _maxSize.HasValue && (item.ResponseSizeBytes < 0 || item.ResponseSizeBytes > _maxSize.Value)) return false;
        if (_structure is { } scope && !scope.Matches(item)) return false;
        if (_excluded?.Contains(item.Domain) == true) return false;

        if (_source switch
        {
            "HTTP" => item.Authority.Scheme != "http",
            "HTTPS" => item.Authority.Scheme != "https",
            "Active" => !item.IsActive,
            "Errors" => !item.IsError,
            "Pinned" => !item.IsPinned,
            _ => false
        }) return false;

        return true;
    }

    internal bool Matches(RequestInfo item, DateTime now)
    {
        if (!MatchesFastFilters(item, now)) return false;
        foreach (var group in _groups)
            if (MatchesGroupMetadata(group, item)) return true;
        return _groups.Length == 0;
    }

    internal async ValueTask<bool> MatchesAsync(RequestInfo item, DateTime now, CancellationToken stop)
    {
        if (!MatchesFastFilters(item, now)) return false;
        foreach (var group in _groups)
        {
            if (!MatchesGroupMetadata(group, item)) continue;
            var matches = true;
            foreach (var clause in group)
            {
                stop.ThrowIfCancellationRequested();
                if (clause.Body == null || await clause.MatchBodyAsync(item, stop).ConfigureAwait(false)) continue;
                matches = false;
                break;
            }
            if (matches) return true;
        }
        return _groups.Length == 0;
    }

    private static bool MatchesGroupMetadata(Clause[] group, RequestInfo item)
    {
        foreach (var clause in group)
            if (clause.Metadata != null && clause.Metadata(item) == clause.Negated) return false;
        return true;
    }

    private static Clause[][] Parse(string query)
    {
        List<Clause[]> groups = [];
        List<Clause> clauses = [];
        foreach (var token in Tokenize(query))
        {
            if (token.Equals("AND", StringComparison.OrdinalIgnoreCase)) continue;
            if (token.Equals("OR", StringComparison.OrdinalIgnoreCase) || token == "|")
            {
                if (clauses.Count == 0) throw new FormatException("OR requires a clause on both sides.");
                groups.Add(clauses.ToArray());
                clauses.Clear();
                continue;
            }

            var exclude = token.StartsWith('!') && token.Length > 1;
            var term = exclude ? token[1..] : token;
            var colon = term.IndexOf(':');
            var field = colon >= 0 ? term[..colon].ToLowerInvariant() : "";
            var value = colon >= 0 ? term[(colon + 1)..] : term;
            if (field is "body" or "request-body" or "response-body")
            {
                clauses.Add(new Clause(null, TextMatcher(value), field == "request-body" ? 1 : field == "response-body" ? 2 : 3, exclude));
                continue;
            }
            Predicate<RequestInfo> match = field switch
            {
                "host" => Text(r => r.Authority.Host, value, "equals"),
                "port" => Number(r => r.Authority.Port ?? (r.Authority.Scheme == "https" ? 443 : r.Authority.Scheme == "http" ? 80 : -1), value, "port"),
                "path" => Text(r => r.Authority.Path, value),
                "url" => Text(r => r.Url, value),
                "method" => Text(r => r.Method, value, "equals"),
                "status" => r => StatusMatches(r, value),
                "type" or "content-type" => Text(r => r.ResponsePayload.ContentType, value),
                "protocol" => Text(r => r.Protocol, value),
                "ssl" or "scheme" => Text(r => r.Authority.Scheme, value, "equals"),
                "tool" => Text(r => r.Status, value, "equals"),
                "header" => Header(value, true, true),
                "request-header" => Header(value, true, false),
                "response-header" => Header(value, false, true),
                "duration" => Number(r => r.Duration?.TotalMilliseconds ?? -1, value, "duration"),
                "ttfb" => Number(r => r.Ttfb?.TotalMilliseconds ?? -1, value, "duration"),
                "size" or "response-size" => Number(r => r.ResponseSizeBytes, value, "size"),
                "request-size" => Number(r => r.RequestSizeBytes, value, "size"),
                "pinned" when bool.TryParse(value, out var pinned) => r => r.IsPinned == pinned,
                "pinned" => throw new FormatException("pinned: requires true or false."),
                _ => Text(r => r.Url, term)
            };
            var methodSlot = field == "method" && !exclude
                ? TrafficSession.MethodSlot(value.Length > 1 && value[0] == '=' ? value[1..] : value)
                : -1;
            clauses.Add(new Clause(match, null, 0, exclude, methodSlot));
        }
        if (clauses.Count > 0) groups.Add(clauses.ToArray());
        else if (groups.Count > 0) throw new FormatException("OR requires a clause on both sides.");
        return groups.ToArray();
    }

    private static IEnumerable<string> Tokenize(string query)
    {
        var buffer = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < query.Length; i++)
        {
            var c = query[i];
            if (c == '\\' && i + 1 < query.Length && query[i + 1] == '"') buffer.Append(query[++i]);
            else if (c == '"') quoted = !quoted;
            else if (!quoted && char.IsWhiteSpace(c))
            {
                if (buffer.Length == 0) continue;
                yield return buffer.ToString();
                buffer.Clear();
            }
            else buffer.Append(c);
        }
        if (quoted) throw new FormatException("Close the quoted search term.");
        if (buffer.Length > 0) yield return buffer.ToString();
    }

    private static Predicate<RequestInfo> Text(Func<RequestInfo, string?> field, string term, string operation = "contains")
    {
        var match = TextMatcher(term, operation);
        return r => match(field(r));
    }

    private static Predicate<string?> TextMatcher(string term, string operation = "contains")
    {
        if (operation != "regex" && term.Length > 1)
        {
            switch (term[0])
            {
                case '=': operation = "equals"; break;
                case '^': operation = "prefix"; break;
                case '$': operation = "suffix"; break;
                case '~': operation = "regex"; break;
                default: goto Pattern;
            }
            term = term[1..];
        }
        Pattern:
        if (term.Length == 0) throw new FormatException("Filter terms cannot be empty.");
        if (operation == "regex" || term.Contains('*'))
        {
            var pattern = operation == "regex" ? term : "\\A" + Regex.Escape(term).Replace("\\*", ".*") + "\\z";
            var compiled = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(25));
            return value => compiled.IsMatch(value ?? "");
        }
        return operation switch
        {
            "equals" => value => string.Equals(value, term, StringComparison.OrdinalIgnoreCase),
            "prefix" => value => value?.StartsWith(term, StringComparison.OrdinalIgnoreCase) == true,
            "suffix" => value => value?.EndsWith(term, StringComparison.OrdinalIgnoreCase) == true,
            _ => value => Contains(value, term)
        };
    }

    private static Predicate<RequestInfo> Header(string value, bool request, bool response) => r =>
    {
        if (request)
            foreach (var header in r.RequestHeaders)
                if (Contains(header.Key, value) || Contains(header.Value, value)) return true;
        if (response)
            foreach (var header in r.ResponseHeaders)
                if (Contains(header.Key, value) || Contains(header.Value, value)) return true;
        return false;
    };

    private static Predicate<RequestInfo> Number(Func<RequestInfo, double> field, string value, string units)
    {
        var greater = value.StartsWith('>');
        var less = value.StartsWith('<');
        if (greater || less) value = value[1..];
        var end = 0;
        while (end < value.Length && (char.IsAsciiDigit(value[end]) || value[end] == '.')) end++;
        if (!double.TryParse(value.AsSpan(0, end), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var limit) || !double.IsFinite(limit))
            throw new FormatException($"Invalid {units} value.");
        limit *= (units, value[end..].ToLowerInvariant()) switch
        {
            (_, "") or ("duration", "ms") or ("size", "b") => 1,
            ("duration", "s") => 1000,
            ("size", "kb") => 1024,
            ("size", "mb") => 1048576,
            _ => throw new FormatException($"Invalid {units} unit.")
        };
        return r => { var actual = field(r); return actual >= 0 && (greater ? actual > limit : less ? actual < limit : actual == limit); };
    }

    private static long? ParseSizeBound(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out var kb) && kb >= 0 && kb < long.MaxValue / 1024d
            ? checked((long)(kb * 1024)) : null;

    private static bool Contains(string? candidate, string term) => candidate?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;

    private static bool StatusMatches(RequestInfo item, string value)
    {
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var code)) return item.StatusCode == code && code > 0;
        if (value.Length == 3 && value.AsSpan(1).Equals("xx", StringComparison.OrdinalIgnoreCase) && char.IsAsciiDigit(value[0]))
            return item.StatusCode > 0 && item.StatusCode / 100 == value[0] - '0';
        return value.ToLowerInvariant() switch
        {
            "pending" => item.IsActive,
            "errors" => item.IsError,
            "successful" => item.StatusCode is >= 200 and < 300,
            "redirects" => item.StatusCode is >= 300 and < 400,
            _ => item.Status.Equals(value, StringComparison.OrdinalIgnoreCase)
        };
    }
}
