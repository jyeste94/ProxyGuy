using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace ProxyGuy.Helpers;

internal sealed class PublicSuffixRules
{
    private static readonly IdnMapping Idn = new();
    private readonly Dictionary<ReadOnlyMemory<char>, Rule> _rules = new(new OrdinalMemoryComparer());

    private PublicSuffixRules() { }

    internal static PublicSuffixRules Parse(TextReader reader)
    {
        var rules = new PublicSuffixRules();
        while (reader.ReadLine() is { } line)
        {
            var text = line.AsSpan().TrimStart();
            if (text.IsEmpty || text.StartsWith("//", StringComparison.Ordinal)) continue;
            var end = 0;
            while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
            text = text[..end];
            if (text.SequenceEqual("*")) continue; // The implicit default already matches one label.

            var rule = Rule.Exact;
            if (text[0] == '!')
            {
                rule = Rule.Exception;
                text = text[1..];
            }
            else if (text.StartsWith("*.", StringComparison.Ordinal))
            {
                rule = Rule.Wildcard;
                text = text[2..];
            }
            if (text.IsEmpty || text.Contains('*') || text.Contains('!'))
                throw new FormatException("Invalid public suffix rule.");

            string name;
            try { name = CanonicalDnsName(text.ToString()); }
            catch (ArgumentException error) { throw new FormatException("Invalid public suffix rule.", error); }
            var key = name.AsMemory();
            rules._rules[key] = rules._rules.GetValueOrDefault(key) | rule;
        }
        if (rules._rules.Count == 0) throw new FormatException("The Public Suffix List has no rules.");
        return rules;
    }

    // Uses the host only; the caller retains the original authority for selection and commands.
    internal string GetGroupKey(string authority)
    {
        var hostPart = authority.AsSpan();
        var port = hostPart.LastIndexOf(':');
        if (port > 0 && (hostPart[port - 1] == ']' || hostPart.IndexOf(':') == port) &&
            ushort.TryParse(hostPart[(port + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out _))
            hostPart = hostPart[..port];

        var bracketed = hostPart.Length > 1 && hostPart[0] == '[' && hostPart[^1] == ']';
        var addressPart = bracketed ? hostPart[1..^1] : hostPart.TrimEnd('.');
        if (IPAddress.TryParse(addressPart, out var address))
            return address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();

        var host = hostPart.Length == authority.Length ? authority : hostPart.ToString();
        try { host = CanonicalDnsName(host); }
        catch (ArgumentException) { return host; }

        // Walk trailing labels, applying the longest match. An exception is itself the
        // registrable domain: it removes one label from the prevailing public suffix.
        var suffix = host.LastIndexOf('.') + 1;
        var exception = -1;
        for (var start = suffix; ;)
        {
            var previous = PreviousLabel(host, start);
            if (_rules.TryGetValue(host.AsMemory(start), out var rule))
            {
                if ((rule & Rule.Exception) != 0) exception = start;
                if ((rule & Rule.Exact) != 0) suffix = Math.Min(suffix, start);
                if ((rule & Rule.Wildcard) != 0 && start != 0) suffix = previous;
            }
            if (start == 0) break;
            start = previous;
        }
        var registrable = exception >= 0 ? exception : PreviousLabel(host, suffix);
        return registrable == 0 ? host : host[registrable..];
    }

    private static string CanonicalDnsName(string name) => Idn.GetAscii(name).TrimEnd('.').ToLowerInvariant();

    private static int PreviousLabel(string host, int start) => start > 1 ? host.LastIndexOf('.', start - 2) + 1 : 0;

    [Flags]
    private enum Rule : byte { Exact = 1, Wildcard = 2, Exception = 4 }

    private sealed class OrdinalMemoryComparer : IEqualityComparer<ReadOnlyMemory<char>>
    {
        public bool Equals(ReadOnlyMemory<char> x, ReadOnlyMemory<char> y) => x.Span.SequenceEqual(y.Span);

        public int GetHashCode(ReadOnlyMemory<char> value) => string.GetHashCode(value.Span, StringComparison.Ordinal);
    }
}
