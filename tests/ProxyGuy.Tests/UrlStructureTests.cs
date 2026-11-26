using ProxyGuy.Helpers;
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

    [Fact]
    public async Task IndexMatchesScanForEncodedRoutesAndKeepsOriginalExchanges()
    {
        await using var bodies = NewStorage();
        var session = new TrafficSession(bodies);
        RequestInfo[] rows =
        [
            Request(1, "http://localhost:8080"),
            Request(2, "http://localhost:8080/?x=1&x=2#fragment"),
            Request(3, "http://localhost:8080/?x=%2F", "POST"),
            Request(4, "http://localhost:8080//"),
            Request(5, "http://localhost:8080///%2F"),
            Request(6, "http://localhost:8080/a/%2F/?x"),
            Request(7, "http://localhost:8080/a/%2f?x="),
            Request(8, "http://localhost:8080/a//"),
            Request(9, "http://localhost:8080/A"),
            Request(10, "http://localhost:8081/a"),
            Request(11, "https://localhost:8080/a", "CONNECT"),
            Request(12, "http://[::1]:8080/a"),
            Request(13, "missing authority")
        ];
        foreach (var row in rows) Assert.True(session.Publish(row));
        AssertMatchesScan(session);

        var rootEndpoint = new UrlScope("localhost:8080", "/", true);
        var filter = new TrafficFilter(rootEndpoint.Authority, "All Traffic", "All", "All", "", false, "", "All", "", "",
            structure: rootEndpoint);
        Assert.Equal(rows[..3], session.Snapshot().Where(row => filter.Matches(row, DateTime.UnixEpoch)).ToArray());
        Assert.Equal(3, Read(session, rootEndpoint with { Exact = false }).Nodes[0].Count);
        Assert.Empty(Read(session, rootEndpoint).Nodes);
        Assert.Throws<OperationCanceledException>(() => session.ReadStructure(null, -1, new CancellationToken(true)));
    }

    [Fact]
    public async Task VersionChangesOnlyForAffectedLevelsAndIgnoresMetadataRevisions()
    {
        await using var bodies = NewStorage();
        var session = new TrafficSession(bodies);
        var original = Request(1, "http://first.example/a?x=1");
        Assert.True(session.Publish(original));
        var root = Read(session, null);
        var host = new UrlScope("first.example", "", false);
        var endpoint = host with { Path = "/a" };
        var before = Read(session, endpoint);
        var observed = session.StructureVersion;
        var revised = Request(1, "http://first.example/a?x=2", "POST") with { Revision = 1 };
        Assert.True(session.Publish(revised));
        Assert.Equal(observed, session.StructureVersion);
        Assert.True(session.Publish(Request(2, "https://tunnel.example/", "CONNECT")));
        Assert.Equal(observed, session.StructureVersion);
        Assert.Null(session.ReadStructure(endpoint, before.Version));

        Assert.True(session.Publish(Request(1, "http://first.example/b") with { Revision = 2 }));
        Assert.Null(session.ReadStructure(null, root.Version)); // Same authority and total.
        Assert.Empty(session.ReadStructure(endpoint, before.Version)!.Value.Nodes);
        Assert.Equal("/b", Assert.Single(Read(session, host).Nodes).Path);

        Assert.True(session.Publish(Request(1, "http://second.example/c") with { Revision = 3 }));
        Assert.Empty(Read(session, host).Nodes);
        Assert.Null(session.LatestInAuthority("first.example"));
        Assert.Equal(1, session.LatestInAuthority("second.example")!.Sequence);
        AssertMatchesScan(session);

        Assert.True(session.Publish(Request(1, "http://second.example/c", "CONNECT") with { Revision = 4, IsActive = false }));
        Assert.Empty(Read(session, null).Nodes);
        Assert.Equal(2, session.Snapshot().Length);
    }

    [Fact]
    public async Task CompactEndpointTokensTrackCountsAndBranchPromotionWithoutInvalidatingAncestors()
    {
        await using var bodies = NewStorage();
        var session = new TrafficSession(bodies);
        var path = "/api/%ZZ/\uD800//";
        var original = Request(1, "http://host.example/plain");
        var first = original with { Authority = original.Authority with { Path = path + "?a=%2F&a=2" } };
        Assert.True(session.Publish(first));
        var scope = new UrlScope(first.Domain, path, false);
        var parent = scope with { Path = path[..^1] };
        var singleton = Read(session, scope);
        Assert.Equal(1, Assert.Single(singleton.Nodes).Count);
        Assert.Null(session.ReadStructure(scope, singleton.Version));

        var second = first with { Sequence = 2, Method = "POST", Authority = first.Authority with { Path = path + "?a=3" } };
        Assert.True(session.Publish(second));
        var duplicate = session.ReadStructure(scope, singleton.Version)!.Value;
        Assert.Equal(2, Assert.Single(duplicate.Nodes).Count);
        var ancestor = Read(session, parent);
        var extended = first with { Revision = 1, Authority = first.Authority with { Path = path + "/%2F?raw=1" } };
        Assert.True(session.Publish(extended));
        var promoted = session.ReadStructure(scope, duplicate.Version)!.Value;
        Assert.Equal(new[] { "This endpoint", "/%2F" }, promoted.Nodes.Select(node => node.Label));
        Assert.All(promoted.Nodes, node => Assert.Equal(1, node.Count));
        Assert.Null(session.ReadStructure(parent, ancestor.Version));
        AssertMatchesScan(session);

        Assert.True(session.Publish(first with { Revision = 2 }));
        var compactAgain = session.ReadStructure(scope, promoted.Version)!.Value;
        Assert.Equal(duplicate.Nodes, compactAgain.Nodes);
        Assert.Null(session.ReadStructure(parent, ancestor.Version));
        session.Remove([2]);
        Assert.Equal(singleton.Nodes, session.ReadStructure(scope, compactAgain.Version)!.Value.Nodes);
        session.Remove([1]);
        Assert.Empty(session.ReadStructure(scope, singleton.Version)!.Value.Nodes);
        AssertMatchesScan(session);
    }

    [Fact]
    public void HighCardinalitySingletonsChargeSegmentAndMapStorageWithoutBranchObjects()
    {
        var index = new UrlStructureIndex();
        const int count = 8_000;
        for (int i = 1; i <= count; i++)
            index.Change(null, Request(i, $"http://host.example/measure/http/{i}?token=not-part-of-segment"));

        Assert.InRange(index.EstimatedBytes, count * 32L, count * 90L);
        index.Clear();
        Assert.Equal(0, index.EstimatedBytes);
    }

    [Fact]
    public async Task RetentionPrunesEvictedRoutesWithoutChangingAnUnaffectedLevel()
    {
        await using var bodies = NewStorage();
        var session = new TrafficSession(bodies);
        session.Configure(4, null, 1024 * 1024);
        Assert.True(session.Publish(Request(1, "http://pinned.example/keep")));
        Assert.True(session.TogglePin(1));
        Assert.True(session.Publish(Request(2, "http://first.example/api//removed")));
        var pinned = new UrlScope("pinned.example", "/keep", false);
        var evicted = new UrlScope("first.example", "/api/", false);
        var pinnedLevel = Read(session, pinned);
        var evictedLevel = Read(session, evicted);

        Assert.True(session.Publish(Request(3, "http://first.example/api/active")));
        Assert.True(session.Publish(Request(4, "http://other.example/four")));
        Assert.True(session.Publish(Request(5, "http://other.example/five")));
        Assert.False(session.TryGet(2, out _));
        Assert.Empty(session.ReadStructure(evicted, evictedLevel.Version)!.Value.Nodes);
        Assert.Null(session.ReadStructure(pinned, pinnedLevel.Version));
        AssertMatchesScan(session);

        session.Remove([3]);
        Assert.DoesNotContain(Read(session, null).Nodes, node => node.Authority == "first.example");
        Assert.True(session.TryGet(1, out var retained));
        Assert.True(retained.IsPinned);
        session.Clear();
        Assert.Empty(Read(session, null).Nodes);
        Assert.Empty(session.ReadStructure(pinned, pinnedLevel.Version)!.Value.Nodes);
        Assert.False(session.Publish(Request(6, "http://other.example/stale")));
        Assert.Equal(1, session.Replace([Request(7, "http://imported.example/new")]));
        AssertMatchesScan(session);
        session.Configure(4, TimeSpan.FromDays(1), 1024 * 1024);
        Assert.False(session.TryGet(7, out _));
        Assert.Empty(Read(session, null).Nodes);
    }

    [Fact]
    public async Task RetentionAccountsForPathDepthAndReleasesHistoricalBranchCapacity()
    {
        await using var bodies = NewStorage();
        var session = new TrafficSession(bodies);
        session.Configure(256, null, 4_096);
        Assert.True(session.Publish(Request(1, "http://host.example" + new string('/', 120))));
        Assert.False(session.TryGet(1, out _)); // The path fits as request text, but its nodes exceed the budget.
        Assert.Empty(Read(session, null).Nodes);

        session.Configure(256, null, 1024 * 1024);
        for (int i = 2; i <= 257; i++) Assert.True(session.Publish(Request(i, $"http://host.example/api/{i}")));
        session.Configure(4, null, 1024 * 1024);
        session.Configure(4, null, 8_192);
        Assert.Equal(4, session.Snapshot().Length);
        AssertMatchesScan(session);
    }

    [Fact]
    public async Task ConcurrentMutationsAndReadsPreserveConsistentCountsAndFinalParity()
    {
        await using var bodies = NewStorage();
        var session = new TrafficSession(bodies);
        const int size = 256;
        var scope = new UrlScope("host.example", "/api", false);
        Parallel.For(1, size + 1, id =>
        {
            Assert.True(session.Publish(Request(id, $"http://host.example/api/{id % 16}?id={id}")));
            var level = Read(session, scope);
            Assert.Contains(level.Nodes, node => node.Path == $"/api/{id % 16}");
            Assert.All(level.Nodes, node => Assert.InRange(node.Count, 1, size / 16));
            Assert.Equal(level.Nodes.Length, level.Nodes.Select(node => node.Path).Distinct(StringComparer.Ordinal).Count());
        });
        Parallel.For(1, size + 1, id =>
        {
            if (id % 2 == 0) session.Remove([id]);
            Assert.All(Read(session, scope).Nodes, node => Assert.InRange(node.Count, 1, size / 16));
        });
        Assert.Equal(size / 2, session.Snapshot().Length);
        Assert.Equal(size / 2, Read(session, scope).Nodes.Sum(node => node.Count));
        AssertMatchesScan(session);
    }

    private static BodyStorage NewStorage() => new(Path.GetTempPath(), error => throw error);

    private static (long Version, UrlStructureNode[] Nodes) Read(TrafficSession session, UrlScope? scope) =>
        session.ReadStructure(scope, -1)!.Value;

    private static void AssertMatchesScan(TrafficSession session)
    {
        var rows = session.Snapshot();
        var pending = new Stack<UrlScope?>();
        pending.Push(null);
        while (pending.TryPop(out var scope))
        {
            var indexed = Read(session, scope).Nodes;
            Assert.Equal(UrlStructure.Children(rows, scope, default), indexed);
            foreach (var child in indexed)
                pending.Push(new UrlScope(child.Authority, child.Path, child.Exact));
        }
    }

    private static RequestInfo Request(long id, string url, string method = "GET") => new()
    {
        Sequence = id, Generation = 1, Time = DateTime.UnixEpoch, Method = method, Url = url, Authority = TrafficAuthority.Parse(url)
    };
}
