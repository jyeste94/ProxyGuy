using ProxyGuy.Models;
using ProxyGuy.Services;
using Xunit;

namespace ProxyGuy.Tests;

public sealed class UrlStructureTests
{
    [Fact]
    public void BrowseKeepsExactPathsAndIndependentExchanges()
    {
        RequestInfo[] rows =
        [
            Request(1, "http://localhost:8080/api/users?id=1&id=2#debug"),
            Request(2, "http://localhost:8080/api/users?id=%2F", "POST"),
            Request(3, "http://localhost:8080/api/users/new"),
            Request(4, "http://localhost:8080/api/users-old"),
            Request(5, "http://localhost:8080/api/user%2Fs"),
            Request(6, "http://localhost:8081/api/users"),
            Request(7, "https://localhost:8080/", "CONNECT"),
            Request(8, "http://localhost:8080/api//users")
        ];
        Assert.Equal(new[] { 6, 1 }, UrlStructure.Children(rows, null, default).Select(node => node.Count));
        Assert.Equal(new[] { "/ (empty segment)", "/user%2Fs", "/users", "/users-old" },
            UrlStructure.Children(rows, new("localhost:8080", "/api", false), default).Select(node => node.Label));
        var subtree = new UrlScope("localhost:8080", "/api/users", false);
        var endpoint = subtree with { Exact = true };
        Assert.Equal(new long[] { 1, 2, 3 }, rows.Where(subtree.Matches).Select(row => row.Sequence));
        Assert.Equal(new long[] { 1, 2 }, rows.Where(endpoint.Matches).Select(row => row.Sequence));
        Assert.Equal("http://localhost:8080/api/users?id=1&id=2#debug", rows[0].Url);
        Assert.Equal("POST", rows[1].Method);
    }

    [Fact]
    public void RootEndpointIsNotAPathPrefixAndCancelledProjectionDoesNotPublish()
    {
        RequestInfo[] rows = [Request(1, "https://[::1]:444/?a=1"), Request(2, "https://[::1]:444/a")];
        Assert.Equal(1, Assert.Single(rows, new UrlScope("[::1]:444", "/", false).Matches).Sequence);
        Assert.Throws<OperationCanceledException>(() => UrlStructure.Children(rows, null, new CancellationToken(canceled: true)));
    }

    private static RequestInfo Request(long id, string url, string method = "GET") => new()
    {
        Sequence = id, Generation = 1, Time = DateTime.UnixEpoch, Method = method, Url = url, Authority = TrafficAuthority.Parse(url)
    };
}
