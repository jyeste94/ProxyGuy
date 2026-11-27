using System.Diagnostics;
using System.Text;
using ProxyGuy.Helpers;
using ProxyGuy.Models;
using ProxyGuy.Services;
using Xunit;
using Xunit.Abstractions;

namespace ProxyGuy.Tests;

public sealed class RepresentativeTrafficFilterTests(RepresentativeTrafficFilterTests.Corpus corpus, ITestOutputHelper output)
    : IClassFixture<RepresentativeTrafficFilterTests.Corpus>
{
    private const int WarmupCount = 5;
    private const int SampleCount = 80;
    private const string ApiWithPort = "api.work.example.test:8443";
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static bool Measure => Environment.GetEnvironmentVariable("PROXYGUY_FILTER_PERF") == "1";

    // Oracles express each workload directly over the fixture, not through a second invocation
    // of the production parser, candidate index, computed status/size fields, or comparator.
    private static readonly Workload[] Cases =
    [
        new("absent-indexed-method", "method:TRACE", row => row.Method == "TRACE", ExpectedCount: 0, CandidateCount: 0),
        new("absent-full-scan", "status:418", row => row.StatusCode == 418, ExpectedCount: 0),
        new("tiny", "path:/diagnostics/rare", row => row.Url.Contains("/diagnostics/rare?", StringComparison.Ordinal),
            ExpectedCount: 10),
        new("ten-percent", "method:=POST", row => row.Method == "pOsT", ExpectedCount: 10_000),
        new("half", "method:GET", row => row.Method == "GET", ExpectedCount: 50_000),
        new("almost-all", "!path:/diagnostics/rare", row => !row.Url.Contains("/diagnostics/rare?", StringComparison.Ordinal),
            ExpectedCount: 99_990),
        new("free-url-query", "View=Audit&token=%2f", row => row.Url.EndsWith("?view=audit&token=%2F", StringComparison.Ordinal)),
        new("domain-with-port", "", row => row.Url.StartsWith("https://" + ApiWithPort + "/", StringComparison.Ordinal),
            Domain: ApiWithPort, ExpectedCount: 9_091, CandidateCount: 9_091),
        new("and-or-negation", "method:POST AND status:2xx !content-type:json OR method:DELETE AND status:errors",
            row => row.Url.StartsWith("https://", StringComparison.Ordinal) &&
                ((row.Method == "pOsT" && row.StatusCode is >= 200 and < 300 && row.ResponsePayload.ContentType != "application/json") ||
                 (row.Method == "DELETE" && IsFailure(row))), Source: "HTTPS"),
        new("active", "status:pending", row => row.Status == "Pending"),
        new("errors", "", IsFailure, Source: "Errors"),
        new("regex-url", """/api/users/[0-9]+/new\?view=(full|audit)&token=%2f$""",
            row => row.Url.EndsWith("/new?view=full&token=%2F", StringComparison.Ordinal) ||
                   row.Url.EndsWith("/new?view=audit&token=%2F", StringComparison.Ordinal), Regex: true),
        new("regex-anchored-long-url", """^https://[^/]+/docs/[0-9]+/x+/reference\?view=(full|audit)&token=%2f$""",
            row => row.Url.StartsWith("https://", StringComparison.Ordinal) &&
                row.Url.Contains("/docs/", StringComparison.Ordinal) && !row.Url.Contains("?view=brief", StringComparison.Ordinal), Regex: true),
        new("numeric", "duration:>0.5s AND duration:<750ms response-size:>1kb size:<4kb request-size:512",
            row => row.Duration is { } duration && duration > TimeSpan.FromMilliseconds(500) && duration < TimeSpan.FromMilliseconds(750) &&
                ResponseBytes(row) is > 1_024 and < 4_096 && row.RequestPayload.DeclaredBytes == 512),
        new("numeric-below-limit", "duration:<0.5s OR response-size:<1kb",
            row => (row.Duration is { } duration && duration < TimeSpan.FromMilliseconds(500)) || ResponseBytes(row) is >= 0 and < 1_024),
        new("duration-ascending", "", _ => true, Column: "Duration", ExpectedCount: Corpus.Count),
        new("duration-descending", "", _ => true, Column: "Duration", Descending: true, ExpectedCount: Corpus.Count),
        new("size-ascending", "", _ => true, Column: "Size", ExpectedCount: Corpus.Count),
        new("size-descending", "", _ => true, Column: "Size", Descending: true, ExpectedCount: Corpus.Count),
        new("status-ascending", "", _ => true, Column: "Code", ExpectedCount: Corpus.Count),
        new("status-descending", "", _ => true, Column: "Code", Descending: true, ExpectedCount: Corpus.Count)
    ];

    public static IEnumerable<object[]> Workloads() => Cases.Select(workload => new object[] { workload.Name });

    [Theory]
    [MemberData(nameof(Workloads))]
    public void FullProjectionMatchesIndependentMetadataOracle(string name)
    {
        var workload = Cases.Single(item => item.Name == name);
        var expected = ReferenceOrder(corpus.Rows.Where(row => workload.Reference(row)), workload).Select(row => row.Sequence).ToArray();
        if (workload.ExpectedCount is int count) Assert.Equal(count, expected.Length);
        else Assert.InRange(expected.Length, 1, Corpus.Count - 1);

        var actual = Project(workload);
        Assert.Equal(workload.CandidateCount, actual.Candidates);
        Assert.Equal(expected, actual.Rows.Select(row => row.Sequence).ToArray());
        if (!Measure) return;

        for (var i = 0; i < WarmupCount; i++) Project(workload);
        var samples = new Phases[SampleCount];
        for (var i = 0; i < samples.Length; i++) samples[i] = Project(workload).Times;
        output.WriteLine(FormattableString.Invariant(
            $"{(workload.Regex ? "regex" : "metadata")}/{name}: {actual.Candidates} candidates, {actual.Rows.Length} matches; p95 ms (n={samples.Length}, warmup={WarmupCount}): compile={P95(samples.Select(s => s.Compile)):F3}, candidates={P95(samples.Select(s => s.Candidates)):F3}, evaluate={P95(samples.Select(s => s.Evaluate)):F3}, projection={P95(samples.Select(s => s.Project)):F3}, sort={P95(samples.Select(s => s.Sort)):F3}, total={P95(samples.Select(s => s.Total)):F3}"));
    }

    [Theory]
    [InlineData("[", true)]
    [InlineData("url:~[", false)]
    public void InvalidRegexIsRejectedAtCompilation(string query, bool regex)
    {
        Assert.ThrowsAny<ArgumentException>(() => new TrafficFilter(null, "All Traffic", "All", "All", query, regex, "", "All", "", ""));
    }

    [Fact]
    public async Task InlineTextBodySearchUsesStoredPreviewRatherThanMetadata()
    {
        const int count = 1_000;
        var matching = TextBody("needle");
        var nonMatching = TextBody("haystack");
        var rows = new RequestInfo[count];
        for (var i = 0; i < count; i++)
            rows[i] = corpus.Rows[i] with { ResponsePayload = i % 4 == 0 ? matching : nonMatching };
        var filter = new TrafficFilter(null, "All Traffic", "All", "All", "response-body:needle", false, "", "All", "", "");
        Assert.True(filter.ReadsBodies);
        var actual = await FindMatchesAsync();
        Assert.Equal(Enumerable.Range(0, count / 4).Select(i => rows[i * 4].Sequence), actual);
        if (!Measure) return;

        for (var i = 0; i < WarmupCount; i++) await FindMatchesAsync();
        var samples = new long[SampleCount];
        for (var i = 0; i < samples.Length; i++)
        {
            var start = Stopwatch.GetTimestamp();
            await FindMatchesAsync();
            samples[i] = Stopwatch.GetTimestamp() - start;
        }
        output.WriteLine(FormattableString.Invariant(
            $"body/inline-text: {count} candidates, {actual.Count} matches, ~1 KiB per preview, no compression or disk I/O; evaluation p95={P95(samples):F3} ms (n={samples.Length}, warmup={WarmupCount})"));

        async Task<List<long>> FindMatchesAsync()
        {
            var matches = new List<long>();
            foreach (var row in rows)
                if (await filter.MatchesAsync(row, Now, default)) matches.Add(row.Sequence);
            return matches;
        }
    }

    private Projection Project(Workload workload)
    {
        // Engine-only full reset, with an unchanged sidebar. No debounce, dispatcher, UI
        // lookup/application, or observable presentation is measured here.
        var start = Stopwatch.GetTimestamp();
        var filter = new TrafficFilter(workload.Domain, workload.Source, "All", "All", workload.Query, workload.Regex, "", "All", "", "");
        var compiled = Stopwatch.GetTimestamp();
        var candidates = corpus.Session.TakeChanges(reset: true, authority: workload.Domain, requiredMethod: filter.RequiredMethod,
            appliedDomainVersion: corpus.DomainVersion)!.Changed;
        var obtained = Stopwatch.GetTimestamp();
        var matched = new List<RequestInfo>();
        var all = filter.MatchesEverything;
        if (!all)
            foreach (var candidate in candidates)
                if (filter.Matches(candidate, Now)) matched.Add(candidate);
        var evaluated = Stopwatch.GetTimestamp();
        var rows = all ? candidates : matched.ToArray();
        var projected = Stopwatch.GetTimestamp();
        new TrafficOrder(workload.Column, workload.Descending).SortProjection(rows);
        var sorted = Stopwatch.GetTimestamp();
        return new(rows, candidates.Length, new(compiled - start, obtained - compiled, evaluated - obtained, projected - evaluated,
            sorted - projected, sorted - start));
    }

    private static IOrderedEnumerable<RequestInfo> ReferenceOrder(IEnumerable<RequestInfo> rows, Workload workload)
    {
        return workload.Column switch
        {
            "Duration" => By(row => row.Duration),
            "Size" => By(ResponseBytes),
            "Code" => By(row => row.StatusCode),
            "ID" => rows.OrderBy(row => row.Sequence),
            _ => throw new ArgumentOutOfRangeException(nameof(workload))
        };

        IOrderedEnumerable<RequestInfo> By<TKey>(Func<RequestInfo, TKey> key) =>
            (workload.Descending ? rows.OrderByDescending(key) : rows.OrderBy(key)).ThenBy(row => row.Sequence);
    }

    private static bool IsFailure(RequestInfo row) => row.StatusCode is >= 400 and <= 599 || row.Status is "Timeout" or "Failed";

    private static long ResponseBytes(RequestInfo row) => row.ResponsePayload.ObservedBytes ?? row.ResponsePayload.DeclaredBytes ?? -1;

    private static CapturedBody TextBody(string ending)
    {
        var bytes = Encoding.UTF8.GetBytes(new string('x', 1_000) + ending);
        return new() { State = BodyState.Available, ContentType = "text/plain", InlineBytes = bytes, StoredBytes = bytes.Length };
    }

    private static double P95(IEnumerable<long> ticks)
    {
        var ordered = ticks.Order().ToArray();
        return ordered[(int)Math.Ceiling(0.95 * ordered.Length) - 1] * 1000d / Stopwatch.Frequency;
    }

    private sealed record Workload(string Name, string Query, Predicate<RequestInfo> Reference, string? Domain = null,
        string Source = "All Traffic", string Column = "ID", bool Descending = false, bool Regex = false,
        int? ExpectedCount = null, int CandidateCount = Corpus.Count);

    private readonly record struct Phases(long Compile, long Candidates, long Evaluate, long Project, long Sort, long Total);
    private readonly record struct Projection(RequestInfo[] Rows, int Candidates, Phases Times);

    public sealed class Corpus : IAsyncLifetime
    {
        internal const int Count = 100_000;
        private static readonly string LongSegment = new('x', 384);
        private static readonly string[] ContentTypes = ["application/json", "text/html", "image/png", "text/css", "application/octet-stream"];
        private static readonly int[] Durations = [0, 50, 499, 500, 501, 600, 749, 750, 751, 1_000, 3_000];
        private static readonly int[] ResponseSizes = [0, 512, 1_024, 1_025, 2_048, 4_095, 4_096, 1_048_576];
        private static readonly int[] RequestSizes = [0, 511, 512, 513, 4_096];
        private readonly BodyStorage _storage = new(Path.GetTempPath(), error => throw error);

        internal RequestInfo[] Rows { get; } = new RequestInfo[Count];
        internal TrafficSession Session { get; private set; } = null!;
        internal long DomainVersion { get; private set; }

        public Task InitializeAsync()
        {
            Session = new TrafficSession(_storage);
            Session.Configure(Count, null, 512L * 1024 * 1024);
            for (var index = 0; index < Count; index++)
            {
                // 7919 is coprime with 100000: every sequence appears once, out of sort order.
                var ordinal = index * 7919 % Count;
                var row = Create(ordinal, Session.Generation);
                Assert.True(Session.Publish(row));
                Rows[index] = row;
            }
            var initial = Session.TakeChanges()!;
            Assert.Equal(Count, initial.Retained);
            Assert.Equal(0, initial.Evicted);
            DomainVersion = initial.DomainVersion;
            return Task.CompletedTask;
        }

        public Task DisposeAsync() => _storage.DisposeAsync().AsTask();

        private static RequestInfo Create(int i, long generation)
        {
            var method = (i % 100) switch
            {
                < 50 => "GET", < 60 => "pOsT", < 75 => "PUT", < 87 => "DELETE", < 95 => "HEAD", < 99 => "OPTIONS", _ => "PATCH"
            };
            var (code, status) = (i % 13) switch
            {
                0 => (0, "Pending"), 1 => (0, "Timeout"), 2 => (0, "Failed"), 3 => (204, "Completed"),
                4 => (201, "Completed"), 5 => (301, "Completed"), 6 => (302, "Completed"), 7 => (400, "Completed"),
                8 => (404, "Completed"), 9 => (500, "Completed"), 10 => (503, "Completed"), _ => (200, "Completed")
            };
            var host = (i % 11) switch
            {
                0 => "https://" + ApiWithPort, 1 => "https://api.work.example.test", 2 => "http://localhost:8080",
                3 => "http://127.0.0.1:8080", 4 => "http://[::1]:8080", 5 => "https://cdn.work.example.test",
                _ => FormattableString.Invariant($"https://edge-{i % 2048:D4}.work.example.test")
            };
            var resource = i % 257;
            var path = i % 10_000 == 0 ? "/diagnostics/rare" : (i % 7) switch
            {
                0 => FormattableString.Invariant($"/api/users/{resource}"),
                1 => FormattableString.Invariant($"/api/users/{resource}/new"),
                2 => FormattableString.Invariant($"/api/users-old/{resource}"),
                3 => FormattableString.Invariant($"/inventory/{resource}"),
                4 => FormattableString.Invariant($"/assets/{resource}.css"),
                5 => FormattableString.Invariant($"/docs/{resource}/{LongSegment}/reference"),
                _ => "/status/%2F"
            };
            var view = (i % 3) switch { 0 => "full", 1 => "audit", _ => "brief" };
            var url = $"{host}{path}?view={view}&token=%2F";
            var size = ResponseSizes[(i / 3) % ResponseSizes.Length];
            return new()
            {
                Sequence = i + 1, Generation = generation, Method = method, Url = url, Authority = TrafficAuthority.Parse(url),
                Time = Now.AddMilliseconds(-i), StatusCode = code, Status = status, IsActive = status == "Pending",
                Duration = status == "Pending" ? null : TimeSpan.FromMilliseconds(Durations[(i / 7) % Durations.Length]),
                RequestPayload = new CapturedBody { DeclaredBytes = RequestSizes[(i / 17) % RequestSizes.Length] },
                ResponsePayload = code == 0 ? default : new CapturedBody
                {
                    DeclaredBytes = i % 2 == 0 ? size + 32 : size,
                    ObservedBytes = i % 2 == 0 ? size : null,
                    ContentType = ContentTypes[(i / 19) % ContentTypes.Length]
                }
            };
        }
    }
}
