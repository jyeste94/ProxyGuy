using System.Net;

namespace ProxyGuy.Models;

public readonly record struct TrafficAuthority(string Host, int? Port, string Key, string Path, string Scheme)
{
    public static TrafficAuthority Parse(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
            return new("", null, "(unknown)", url, "");

        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        var port = uri.IsDefaultPort ? (int?)null : uri.Port;
        if (host.Contains(':') && IPAddress.TryParse(host, out var address))
            host = address.ToString();
        var displayHost = host.Contains(':') ? $"[{host}]" : host;
        var authority = port is null ? displayHost : $"{displayHost}:{port}";
        var start = url.IndexOf("://", StringComparison.Ordinal);
        start = start < 0 ? -1 : url.AsSpan(start + 3).IndexOfAny('/', '?', '#') is var offset && offset >= 0 ? start + 3 + offset : -1;
        var end = start < 0 ? -1 : url.IndexOf('#', start);
        var path = start < 0 || url[start] == '#' ? "/" : end < 0 ? url[start..] : url[start..end];
        return new(host, port, authority, path.StartsWith('?') ? "/" + path : path, uri.Scheme);
    }

    public static IEnumerable<KeyValuePair<string, string>> ParseQuery(string path)
    {
        var query = path.IndexOf('?');
        if (query < 0 || query == path.Length - 1)
            yield break;

        foreach (var parameter in path[(query + 1)..].Split('&'))
        {
            var separator = parameter.IndexOf('=');
            yield return separator < 0
                ? new(Uri.UnescapeDataString(parameter), "")
                : new(Uri.UnescapeDataString(parameter[..separator]), Uri.UnescapeDataString(parameter[(separator + 1)..]));
        }
    }
}
