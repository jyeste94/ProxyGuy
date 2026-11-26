using System.Diagnostics;
using System.Text;
using ProxyGuy.Helpers;
using ProxyGuy.Models;
using ProxyGuy.Services;
using Xunit;
using Xunit.Abstractions;

namespace ProxyGuy.Tests;

public sealed class TrafficSessionTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("https://API.Example.COM.:443/%2f?id=1&id=2", "api.example.com", "/%2f?id=1&id=2")]
    [InlineData("http://localhost:5000", "localhost:5000", "/")]
    [InlineData("http://[::1]:8080?q=", "[::1]:8080", "/?q=")]
    [InlineData("https://bücher.example/", "xn--bcher-kva.example", "/")]
    [InlineData("absolutely invalid", "(unknown)", "absolutely invalid")]
    public void AuthoritiesKeepPortsAndOriginalEscapes(string url, string authority, string path)
    {
        var result = TrafficAuthority.Parse(url);
        Assert.Equal(authority, result.Key);
        Assert.Equal(path, result.Path);
    }

    [Fact]
    public void QueryPreservesOrderDuplicatesAndEmptyValues()
    {
        var query = TrafficAuthority.ParseQuery("/x?name=a%26b&name=&flag&third=a%3Db").ToArray();
        Assert.Equal(new[] { new KeyValuePair<string, string>("name", "a&b"), new("name", ""), new("flag", ""), new("third", "a=b") }, query);
    }

    [Fact]
    public async Task LateEventsCannotRecreateClearedRowsOrOverwriteTerminalRevisions()
    {
        await using var bodies = NewStorage();
        var session = new TrafficSession(bodies);
        var first = Make(1, session.BeginCapture()!.Value);
        Assert.True(session.Publish(first));
        Assert.True(session.Publish(first with { Revision = 3, IsActive = false, StatusCode = 200 }));
        Assert.False(session.Publish(first with { Revision = 2, Status = "Paused" }));
        Assert.False(session.Publish(first with { Revision = 4, Status = "Pending" }));
        Assert.Equal(200, Assert.Single(session.TakeChanges()!.Changed).StatusCode);
        session.Clear();
        Assert.False(session.Publish(first with { Revision = 4, IsActive = false }));
        Assert.False(session.Publish(first with { Sequence = 2 }));
        Assert.Empty(session.TakeChanges()!.Changed);
    }

    [Fact]
    public async Task PauseRejectsNewAdmissionsButFinishesAlreadyRecordedRequests()
    {
        await using var bodies = NewStorage();
        var session = new TrafficSession(bodies);
        var request = Make(1, session.BeginCapture()!.Value);
        session.Publish(request);
        session.Recording = false;
        Assert.Null(session.BeginCapture());
        Assert.True(session.Publish(request with { Revision = 1, IsActive = false, StatusCode = 404 }));
        var change = session.TakeChanges()!;
        Assert.Equal(0, change.Active);
        var domain = Assert.Single(change.Domains);
        Assert.Equal(0, domain.Active);
        Assert.Equal(1, domain.Errors);
    }

    [Fact]
    public async Task RetentionProtectsPinsAndDoesNotResurrectEvictedExchanges()
    {
        await using var bodies = NewStorage();
        var session = new TrafficSession(bodies);
        session.Configure(4, null, 16L * 1024 * 1024);
        var first = Make(1, session.Generation);
        var evicted = Make(2, session.Generation);
        session.Publish(first);
        Assert.True(session.TogglePin(1));
        session.Publish(evicted);
        for (int i = 3; i <= 5; i++) session.Publish(Make(i, session.Generation));
        Assert.False(session.Publish(evicted with { Revision = 1, IsActive = false }));
        var result = session.TakeChanges()!;
        Assert.Equal(1, result.Evicted);
        Assert.Equal(4, result.Retained);
        Assert.Equal(4, Assert.Single(result.Domains).Total);
        Assert.Contains(result.Changed, x => x.Sequence == 1 && x.IsPinned);
    }

    [Fact]
    public async Task CaptureBodyIsByteAccurateAndReadsCanBeCancelled()
    {
        await using var storage = NewStorage();
        storage.SetMemoryQuota(0);
        var text = new string('ñ', 6000);
        var data = Encoding.UTF8.GetBytes(text);
        var metadata = new CapturedBody { DeclaredBytes = data.LongLength, ContentType = "text/plain; charset=utf-8" };
        var saved = await storage.SaveAsync(1, 1, true, metadata, data);
        Assert.Equal(12000, saved.StoredBytes);
        Assert.Equal(text, await BodyStorage.LoadTextAsync(saved));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BodyStorage.LoadTextAsync(saved, new CancellationToken(true)));
        storage.SetQuota(data.Length);
        var over = await storage.SaveAsync(1, 2, true, metadata, data);
        Assert.Equal(BodyState.QuotaExceeded, over.State);
    }

    [Fact]
    public void QueryOperatorsAndNumericalOrderUseRealMeasurements()
    {
        var item = Make(1, 1) with { Method = "POST", StatusCode = 201, Duration = TimeSpan.FromMilliseconds(520),
            ResponsePayload = new CapturedBody { DeclaredBytes = 102_401, ContentType = "application/json" } };
        var filter = Filter("method:POST status:2xx duration:>500ms size:>100kb OR method:DELETE");
        Assert.True(filter.Matches(item, DateTime.UtcNow));
        Assert.False(filter.Matches(item with { ResponsePayload = default, StatusCode = 500 }, DateTime.UtcNow));
        Assert.False(Filter("host:api.example.test").Matches(item with { Authority = TrafficAuthority.Parse("http://api.example.test.bad.test/") }, DateTime.UtcNow));
        Assert.ThrowsAny<ArgumentException>(() => Filter("url:~["));
        Assert.True(new TrafficOrder("Size", false).Compare(item, item with { ResponsePayload = new() { DeclaredBytes = 1_000_000 } }) < 0);
    }

    [Fact]
    public async Task RequiredMethodShortcutPreservesDeltasAndOrSemantics()
    {
        await using var storage = NewStorage();
        var session = new TrafficSession(storage);
        session.Configure(2, null, 16L * 1024 * 1024);
        var get = Make(1, session.Generation);
        var post = Make(2, session.Generation) with { Method = "pOsT", StatusCode = 201 };
        session.Publish(get);
        var exact = Filter("method:=POST status:2xx");
        var empty = session.TakeChanges(true, requiredMethod: exact.RequiredMethod)!;
        Assert.Empty(empty.Changed);
        Assert.Equal(1, Assert.Single(empty.Domains).Total);
        session.Publish(post);
        var delta = session.TakeChanges(requiredMethod: exact.RequiredMethod)!;
        Assert.True(delta.SnapshotVersion > empty.SnapshotVersion);
        Assert.Equal(2, Assert.Single(delta.Changed, r => exact.Matches(r, DateTime.UtcNow)).Sequence);
        session.Publish(Make(3, session.Generation));
        session.Publish(Make(4, session.Generation));
        Assert.Empty(session.TakeChanges(true, requiredMethod: exact.RequiredMethod)!.Changed);
        foreach (var text in new[] { "method:POST OR method:GET", "!method:POST", "method:^G", "method:~G.T", "method:G*T" })
        {
            var filter = Filter(text);
            var candidates = session.TakeChanges(true, requiredMethod: filter.RequiredMethod)!.Changed;
            Assert.Equal(new long[] { 3, 4 }, candidates.Where(r => filter.Matches(r, DateTime.UtcNow))
                .Select(r => r.Sequence).Order().ToArray());
        }
        session.Clear();
        Assert.Empty(session.TakeChanges(true, requiredMethod: exact.RequiredMethod)!.Changed);
    }

    [Fact]
    public async Task FilterResetsDoNotRedrawAnUnchangedSidebarAndCanRecoverDiscardedDeltas()
    {
        await using var storage = NewStorage();
        var session = new TrafficSession(storage);
        session.Publish(Make(1, session.Generation));
        var initial = session.TakeChanges()!;
        Assert.True(initial.ResetsDomains);
        var filter = session.TakeChanges(true, appliedDomainVersion: initial.DomainVersion)!;
        Assert.False(filter.ResetsDomains);
        Assert.Empty(filter.Domains);
        session.Publish(Make(2, session.Generation, "second"));
        session.TakeChanges(); // The UI discarded this snapshot because a newer filter superseded it.
        var recovery = session.TakeChanges(true, appliedDomainVersion: initial.DomainVersion)!;
        Assert.True(recovery.ResetsDomains);
        Assert.Equal(new[] { "api.example.test:8080", "second.example.test:8080" },
            recovery.Domains.Select(stats => stats.Authority).Order().ToArray());
        session.Clear();
        var cleared = session.TakeChanges(appliedDomainVersion: recovery.DomainVersion)!;
        Assert.True(cleared.ResetsDomains);
        Assert.Empty(cleared.Domains);
    }

    [Fact]
    public async Task BodySearchCombinesFieldsAndDoesNotTreatMissingBytesAsANegativeMatch()
    {
        await using var storage = NewStorage();
        var item = Make(1, 1) with { Method = "POST", StatusCode = 401 };
        var bytes = Encoding.UTF8.GetBytes(new string(' ', 10_000) + "invalid token");
        var captured = await storage.SaveAsync(1, 1, true, new CapturedBody { ContentType = "text/plain" }, bytes);
        var query = Filter("method:POST response-body:\"invalid token\" OR status:404");
        Assert.True(await query.MatchesAsync(item with { ResponsePayload = captured }, DateTime.UtcNow, default));
        Assert.False(await query.MatchesAsync(item, DateTime.UtcNow, default));
        Assert.True(await query.MatchesAsync(item with { StatusCode = 404 }, DateTime.UtcNow, default));
        Assert.False(await Filter("!response-body:token").MatchesAsync(item with
        {
            ResponsePayload = new CapturedBody { State = BodyState.Omitted }
        }, DateTime.UtcNow, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await query.MatchesAsync(
            item with { ResponsePayload = captured }, DateTime.UtcNow, new CancellationToken(true)));
    }

    [Theory]
    [InlineData(1_000)]
    [InlineData(10_000)]
    [InlineData(50_000)]
    [InlineData(100_000)]
    public async Task Scale_ConcurrentIngressAndBackpressureKeepTerminalRows(int size)
    {
        await using var storage = NewStorage();
        var session = new TrafficSession(storage);
        session.Configure(100_000, null, 512L * 1024 * 1024);
        session.TakeChanges();
        var generation = session.Generation;
        var timer = Stopwatch.StartNew();
        Parallel.For(1, size + 1, i =>
        {
            var item = Make(i, generation, (i % 1000).ToString());
            session.Publish(item);
            session.Publish(item with { Revision = 1, IsActive = false, StatusCode = 200 });
        });
        var captureMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        var snapshot = session.Snapshot();
        var filter = Filter("method:GET status:2xx OR method:POST");
        var now = DateTime.UtcNow;
        var matches = snapshot.Count(r => filter.Matches(r, now));
        output.WriteLine($"{size:N0} synthetic exchanges; 2 revisions each: ingress {captureMs:F2} ms; snapshot + filter {timer.Elapsed.TotalMilliseconds:F2} ms");
        Assert.Equal(size, matches);
        Assert.Equal(size, snapshot.Select(x => x.Sequence).Distinct().Count());
        Assert.All(snapshot, x => Assert.False(x.IsActive));
        Assert.Equal(Math.Min(size, 1000), session.TakeChanges()!.DomainCount);
    }

    private static TrafficFilter Filter(string text) => new(null, "All Traffic", "All", "All", text, false, "", "All", "", "");

    private static BodyStorage NewStorage() => new(Path.GetTempPath(), error => throw error);

    private static RequestInfo Make(long id, long generation, string domainPrefix = "api")
    {
        var url = $"http://{domainPrefix}.example.test:8080/items/{id}?q=%2F";
        return new RequestInfo { Sequence = id, Generation = generation, Method = "GET", Time = DateTime.UtcNow,
            Url = url, Authority = TrafficAuthority.Parse(url) };
    }
}
