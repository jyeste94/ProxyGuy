using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using ProxyGuy.Models;

namespace ProxyGuy.Services;

public class SslManager
{
    private static readonly SslManager _instance = new();
    public static SslManager Instance => _instance;

    // The UI owns this collection. Network callbacks only read the published snapshot.
    public ObservableCollection<SslRule> Rules { get; } = new();

    private readonly HashSet<SslRule> _observedRules = new();
    private List<HostRule> _enabledRules = new();

    private SslManager()
    {
        Rules.CollectionChanged += OnRulesChanged;
    }

    public bool ShouldDecrypt(string host)
    {
        var snapshot = Volatile.Read(ref _enabledRules);
        if (snapshot.Count == 0 || string.IsNullOrWhiteSpace(host))
            return false;

        var normalized = NormalizeHost(host);
        if (normalized is null)
            return false;

        foreach (var rule in snapshot)
        {
            if (rule.Matches(normalized))
                return true;
        }

        return false;
    }

    internal byte[]? GetOriginRoot(string host)
    {
        var normalized = NormalizeHost(host);
        if (normalized is null) return null;
        foreach (var rule in Volatile.Read(ref _enabledRules))
            if (rule.OriginRoot is { } root && rule.Matches(normalized)) return root;
        return null;
    }

    internal bool SetOriginRoot(SslRule rule, byte[]? der)
    {
        if (!Rules.Contains(rule) || !TryParseRule(rule.HostPattern, out var parsed) || parsed.IsWildcard) return false;
        rule.OriginRoot = der;
        return true;
    }

    public bool AddRule(string pattern)
    {
        if (!TryParseRule(pattern, out var parsed))
            return false;

        foreach (var rule in Rules)
        {
            if (TryParseRule(rule.HostPattern, out var existing) &&
                existing.IsWildcard == parsed.IsWildcard &&
                string.Equals(existing.Host, parsed.Host, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        Rules.Add(new SslRule { HostPattern = parsed.IsWildcard ? "*." + parsed.Host : parsed.Host });
        return true;
    }

    public void RemoveRule(SslRule rule) => Rules.Remove(rule);

    private void OnRulesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var rule in _observedRules)
                rule.PropertyChanged -= OnRuleChanged;
            _observedRules.Clear();
        }
        else if (e.OldItems is not null)
        {
            foreach (SslRule rule in e.OldItems)
            {
                if (!Rules.Contains(rule) && _observedRules.Remove(rule))
                    rule.PropertyChanged -= OnRuleChanged;
            }
        }

        foreach (var rule in Rules)
        {
            if (_observedRules.Add(rule))
                rule.PropertyChanged += OnRuleChanged;
        }

        PublishRules();
    }

    private void OnRuleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SslRule.IsEnabled) or nameof(SslRule.HostPattern) or nameof(SslRule.OriginRoot))
            PublishRules();
    }

    private void PublishRules()
    {
        var snapshot = new List<HostRule>(Rules.Count);
        foreach (var rule in Rules)
        {
            if (!rule.IsEnabled || !TryParseRule(rule.HostPattern, out var parsed)) continue;
            if (!parsed.IsWildcard && rule.OriginRoot is { } supplied && TlsOriginTrust.TryReadRoot(supplied, out var root))
                parsed = parsed with { OriginRoot = root };
            snapshot.Add(parsed);
        }

        Volatile.Write(ref _enabledRules, snapshot);
    }

    private static bool TryParseRule(string? pattern, out HostRule rule)
    {
        rule = default;
        if (string.IsNullOrWhiteSpace(pattern))
            return false;

        pattern = pattern.Trim();
        var wildcard = pattern.StartsWith("*.", StringComparison.Ordinal);
        var host = NormalizeHost(wildcard ? pattern[2..] : pattern);
        if (host is null || host.Contains('*'))
            return false;

        var kind = Uri.CheckHostName(host);
        if (kind == UriHostNameType.Unknown ||
            wildcard && (kind != UriHostNameType.Dns || !host.Contains('.')))
            return false;

        rule = new HostRule(host, wildcard);
        return true;
    }

    private static string? NormalizeHost(string host)
    {
        host = host.Trim().TrimEnd('.');
        if (host.Contains(':'))
        {
            // IPAddress parsing also accepts bracketed literals followed by a port.
            if (host.Contains('[') && !(host.StartsWith('[') && host.EndsWith(']')))
                return null;

            return IPAddress.TryParse(host, out var address) ? address.ToString() : null;
        }

        foreach (var character in host)
        {
            if (character <= 0x7f)
                continue;

            try { return new IdnMapping().GetAscii(host); }
            catch (ArgumentException) { return null; }
        }

        return host;
    }

    private readonly record struct HostRule(string Host, bool IsWildcard, byte[]? OriginRoot = null)
    {
        public bool Matches(string candidate)
        {
            if (!IsWildcard)
                return string.Equals(candidate, Host, StringComparison.OrdinalIgnoreCase);

            return candidate.Length > Host.Length + 1 &&
                candidate[candidate.Length - Host.Length - 1] == '.' &&
                candidate.EndsWith(Host, StringComparison.OrdinalIgnoreCase);
        }
    }
}
