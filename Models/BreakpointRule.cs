using System;

namespace ProxyGuy.Models;

public sealed record BreakpointRule
{
    public string Id { get; init; } = Guid.NewGuid().ToString();
    public bool IsEnabled { get; init; } = true;
    public string UrlPattern { get; init; } = string.Empty;

    internal bool Matches(string url)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var text = url.AsSpan();
        var pattern = UrlPattern.AsSpan();
        var firstWildcard = pattern.IndexOf('*');
        if (firstWildcard < 0)
            return !pattern.IsEmpty && text.Contains(pattern, comparison);

        var prefix = pattern[..firstWildcard];
        if (!text.StartsWith(prefix, comparison))
            return false;

        text = text[prefix.Length..];
        pattern = pattern[(firstWildcard + 1)..];
        var lastWildcard = pattern.LastIndexOf('*');
        if (lastWildcard < 0)
            return text.EndsWith(pattern, comparison);

        var suffix = pattern[(lastWildcard + 1)..];
        if (!text.EndsWith(suffix, comparison))
            return false;

        // Reserve both anchors, then find each interior literal in order without backtracking.
        text = text[..(text.Length - suffix.Length)];
        pattern = pattern[..lastWildcard];
        while (!pattern.IsEmpty)
        {
            var wildcard = pattern.IndexOf('*');
            var literal = wildcard < 0 ? pattern : pattern[..wildcard];
            if (!literal.IsEmpty)
            {
                var offset = text.IndexOf(literal, comparison);
                if (offset < 0)
                    return false;

                text = text[(offset + literal.Length)..];
            }

            if (wildcard < 0)
                break;

            pattern = pattern[(wildcard + 1)..];
        }

        return true;
    }
}
