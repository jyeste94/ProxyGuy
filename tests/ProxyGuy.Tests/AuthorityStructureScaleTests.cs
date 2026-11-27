using ProxyGuy.Helpers;
using ProxyGuy.Models;
using ProxyGuy.Services;
using Xunit;

namespace ProxyGuy.Tests;

public sealed class AuthorityStructureScaleTests
{
    [Fact]
    public async Task ManyAuthoritiesKeepExactAndPrefixCountsAsRetentionRolls()
    {
        const int authorities = 2_048;
        const string newcomer = "new.scale.example.test";
        await using var bodies = new BodyStorage(Path.GetTempPath(), error => throw error);
        var session = new TrafficSession(bodies);
        session.Configure(authorities * 4, null, 128L * 1024 * 1024);

        // Publish reverse-sorted authorities so reading the root must establish its own order.
        for (var i = authorities - 1; i >= 0; i--)
        {
            var authority = Authority(i);
            var endpoint = Endpoint(i);
            Publish(authority, endpoint + "?id=1&id=2", code: 0);
            Publish(authority, endpoint + "?id=%2F", code: 404);
            Publish(authority, endpoint + "/details/%2F");
            Publish(authority, endpoint + "-old");
        }
        var initial = session.TakeChanges()!;
        Assert.Equal(authorities * 4, initial.Retained);
        Assert.Equal(authorities, initial.DomainCount);
        var expectedRoot = Enumerable.Range(0, authorities).Select(Authority).Select(key => new UrlStructureNode(key, key, "", false, 4)).ToArray();
        Assert.Equal(expectedRoot, Read(null).Nodes);
        var authorityToEvict = Authority(authorities - 1);
        var route = Endpoint(authorities - 1);
        var host = new UrlScope(authorityToEvict, "", false);
        var prefix = new UrlScope(authorityToEvict, route, false);
        var exact = prefix with { Exact = true };
        var unaffected = new UrlScope(Authority(0), Endpoint(0), false);
        var unaffectedVersion = Read(unaffected).Version;
        Assert.Equal((4, 1, 1), Counts(initial, authorityToEvict));
        Assert.Equal(new[] { new UrlStructureNode("/api", authorityToEvict, "/api", false, 4) }, Read(host).Nodes);
        Assert.Equal(new[] { (route, 3), (route + "-old", 1) },
            Read(new UrlScope(authorityToEvict, "/api/items", false)).Nodes.Select(node => (node.Path, node.Count)));
        Assert.Equal(new[] { (route, true, 2), (route + "/details", false, 1) },
            Read(prefix).Nodes.Select(node => (node.Path, node.Exact, node.Count)));
        Assert.Equal(new long[] { 1, 2 }, MatchingIds(exact));
        Assert.Equal(new long[] { 1, 2, 3 }, MatchingIds(prefix));

        Publish(newcomer, "/incoming/1");
        var first = session.TakeChanges(appliedDomainVersion: initial.DomainVersion)!;
        Assert.False(first.Reset);
        Assert.Equal(new long[] { 1 }, first.Removed);
        Assert.Equal((3, 0, 1), Counts(first, authorityToEvict));
        Assert.Equal((1, 0, 0), Counts(first, newcomer));
        Assert.Equal(new[] { (route, true, 1), (route + "/details", false, 1) },
            Read(prefix).Nodes.Select(node => (node.Path, node.Exact, node.Count)));
        Assert.Equal(new long[] { 2 }, MatchingIds(exact));
        Assert.Equal(new long[] { 2, 3 }, MatchingIds(prefix));

        Publish(newcomer, "/incoming/2");
        Publish(newcomer, "/incoming/3");
        Publish(newcomer, "/incoming/4");
        var final = session.TakeChanges(appliedDomainVersion: first.DomainVersion)!;
        Assert.Equal(4, final.Evicted);
        Assert.Equal(authorities, final.DomainCount);
        Assert.Equal(new long[] { 2, 3, 4 }, final.Removed.Order());
        Assert.Equal((0, 0, 0), Counts(final, authorityToEvict));
        Assert.Equal((4, 0, 0), Counts(final, newcomer));
        Assert.Empty(Read(host).Nodes);
        Assert.Empty(MatchingIds(prefix));
        Assert.Null(session.ReadStructure(unaffected, unaffectedVersion));
        Assert.Equal(new[] { new UrlStructureNode(newcomer, newcomer, "", false, 4) }.Concat(expectedRoot[..^1]), Read(null).Nodes);

        void Publish(string authority, string target, int code = 200)
        {
            var url = $"https://{authority}{target}";
            Assert.True(session.Publish(new RequestInfo
            {
                Sequence = session.AllocateSequence(), Generation = session.Generation, Time = DateTime.UnixEpoch,
                Method = "GET", Url = url, Authority = TrafficAuthority.Parse(url), StatusCode = code,
                Status = code == 0 ? "Pending" : "Completed", IsActive = code == 0
            }));
        }

        (long Version, UrlStructureNode[] Nodes) Read(UrlScope? scope) => session.ReadStructure(scope, -1)!.Value;

        IEnumerable<long> MatchingIds(UrlScope scope)
        {
            var filter = new TrafficFilter(scope.Authority, "All Traffic", null, null, "", false, "", "All", "", "", structure: scope);
            return session.SnapshotAuthority(scope.Authority).Where(row => filter.Matches(row, DateTime.UnixEpoch)).Select(row => row.Sequence).Order();
        }
    }

    private static string Authority(int i) => FormattableString.Invariant($"node-{i:D4}.scale.example.test:8443");
    private static string Endpoint(int i) => FormattableString.Invariant($"/api/items/{i:D4}");

    private static (int Total, int Active, int Errors) Counts(TrafficChanges changes, string authority)
    {
        var stats = Assert.Single(changes.Domains, item => item.Authority == authority);
        return (stats.Total, stats.Active, stats.Errors);
    }
}
