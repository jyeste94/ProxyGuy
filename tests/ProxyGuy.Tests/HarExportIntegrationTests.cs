using System.Text;
using System.Text.Json;
using ProxyGuy.Helpers;
using ProxyGuy.Models;
using ProxyGuy.Services;
using Xunit;

namespace ProxyGuy.Tests;

public sealed class HarExportIntegrationTests
{
    private const string FirstDomain = "first.example.test";
    private const string SecondDomain = "second.example.test";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);
    private static readonly DateTime Started = new(2026, 10, 15, 12, 30, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(1)]
    [InlineData(1_000)]
    [InlineData(10_000)]
    [InlineData(50_000)]
    [InlineData(100_000)]
    public async Task WritesCompleteHarToTempFileWithoutPicker(int count)
    {
        await using var output = OpenTempHar();
        var requests = Enumerable.Range(1, count).Select(static id => CreateRequest(id));
        await HarHelper.WriteAsync(output, requests, redact: true);
        output.Position = 0;
        using var document = await JsonDocument.ParseAsync(output);
        var log = document.RootElement.GetProperty("log");
        Assert.Equal("1.2", log.GetProperty("version").GetString());
        Assert.Equal("ProxyGuy", log.GetProperty("creator").GetProperty("name").GetString());
        var entries = log.GetProperty("entries");
        Assert.Equal(count, entries.GetArrayLength());
        var sequence = 0;
        foreach (var entry in entries.EnumerateArray())
        {
            sequence++;
            Assert.Equal(Url(sequence), entry.GetProperty("request").GetProperty("url").GetString());
            Assert.Equal(Started.AddTicks(sequence), entry.GetProperty("startedDateTime").GetDateTime());
            Assert.Equal(200, entry.GetProperty("response").GetProperty("status").GetInt32());
        }
    }

    [Theory]
    [InlineData("Selected", 100)]
    [InlineData("Domain", 200)]
    [InlineData("Filtered", 133)]
    [InlineData("Session", 400)]
    public async Task WritesCapturedScopeWhileIngressContinues(string scope, int expectedCount)
    {
        using var scratch = new ScratchDirectory();
        await using var bodies = scratch.OpenBodyStorage();
        var session = new TrafficSession(bodies);
        session.Configure(400, null, 16 * 1024 * 1024);
        for (var i = 1; i <= 400; i++)
            Assert.True(session.Publish(CreateRequest(i, session.Generation)));

        var filter = new TrafficFilter(null, "All", "POST", null, "", false, "", "", "", "");
        var selected = Enumerable.Range(1, 100).Select(static i => 4L * i).ToHashSet();
        var retained = session.Snapshot();
        var snapshot = scope switch
        {
            "Selected" => retained.Where(row => selected.Contains(row.Sequence)).ToArray(),
            "Domain" => retained.Where(row => row.Domain == FirstDomain).ToArray(),
            "Filtered" => retained.Where(row => filter.Matches(row, Started)).ToArray(),
            "Session" => retained,
            _ => throw new ArgumentOutOfRangeException(nameof(scope))
        };
        Assert.Equal(expectedCount, snapshot.Length);
        Array.Sort(snapshot, new TrafficOrder("Time", false));

        using var output = new PausedWriteStream();
        var consumed = 0;
        var export = HarHelper.WriteAsync(output, snapshot.Select(row =>
        {
            consumed++;
            return row;
        }), redact: false);
        try
        {
            await output.Started.Task.WaitAsync(TestTimeout);
            Assert.InRange(consumed, 1, snapshot.Length - 1);
            // A slow destination must not keep the session lock: this runs before the write is released.
            await Task.Run(() =>
            {
                var last = snapshot[^1];
                Assert.True(session.Publish(last with { Revision = 1, StatusCode = 503, IsActive = false }));
                Assert.True(session.Publish(CreateRequest(401, session.Generation)));
                Assert.True(session.TryGet(last.Sequence, out var updated));
                Assert.Equal(503, updated.StatusCode);
                Assert.False(session.TryGet(1, out _));
                Assert.True(session.TryGet(401, out _));
            }).WaitAsync(TestTimeout);
        }
        finally
        {
            output.Resume.TrySetResult();
            await export.WaitAsync(TestTimeout);
        }

        output.Position = 0;
        using var document = await JsonDocument.ParseAsync(output);
        var entries = document.RootElement.GetProperty("log").GetProperty("entries");
        Assert.Equal(expectedCount, entries.GetArrayLength());
        var index = 0;
        foreach (var entry in entries.EnumerateArray())
        {
            Assert.Equal(snapshot[index++].Url, entry.GetProperty("request").GetProperty("url").GetString());
            Assert.Equal(200, entry.GetProperty("response").GetProperty("status").GetInt32());
        }
    }

    [Fact]
    public async Task FileBodyIsExportedWhenRetainedAndMarkedMissingAfterEviction()
    {
        using var scratch = new ScratchDirectory();
        await using var bodies = scratch.OpenBodyStorage();
        bodies.SetMemoryQuota(0);
        var session = new TrafficSession(bodies);
        session.Configure(1, null, 16 * 1024 * 1024);
        const string text = "café";
        var bytes = Encoding.Latin1.GetBytes(text);
        var body = await bodies.SaveAsync(session.Generation, 1, true,
            new CapturedBody { DeclaredBytes = bytes.Length, ContentType = "text/plain; charset=iso-8859-1" }, bytes);
        Assert.NotNull(body.Path);
        Assert.True(session.Publish(CreateRequest(1, session.Generation) with { ResponsePayload = body }));
        var snapshot = session.Snapshot();

        using var retained = new MemoryStream();
        await HarHelper.WriteAsync(retained, snapshot, redact: false);
        retained.Position = 0;
        using var complete = await JsonDocument.ParseAsync(retained);
        Assert.Equal(text, Content(complete).GetProperty("text").GetString());

        Assert.True(session.Publish(CreateRequest(2, session.Generation)));
        Assert.False(session.TryGet(1, out _));
        await bodies.DisposeAsync(); // Drain the queued eviction before reopening the body from the old snapshot.
        Assert.False(File.Exists(body.Path));

        using var evicted = new MemoryStream();
        await HarHelper.WriteAsync(evicted, snapshot, redact: false);
        evicted.Position = 0;
        using var incomplete = await JsonDocument.ParseAsync(evicted);
        var content = Content(incomplete);
        Assert.Equal(bytes.Length, content.GetProperty("size").GetInt32());
        Assert.False(content.TryGetProperty("text", out _));
        Assert.Contains("no longer retained", content.GetProperty("comment").GetString());
    }

    [Fact]
    public async Task InvalidUtf8TextIsExportedAsOriginalBytesInsteadOfReplacingCharacters()
    {
        byte[] bytes = [0xC3, 0x28];
        var request = CreateRequest(1) with
        {
            ResponsePayload = new CapturedBody
            {
                State = BodyState.Available, DeclaredBytes = bytes.Length, StoredBytes = bytes.Length,
                ContentType = "text/plain; charset=utf-8", InlineBytes = bytes
            }
        };
        using var output = new MemoryStream();
        await HarHelper.WriteAsync(output, [request], redact: false);
        output.Position = 0;
        using var document = await JsonDocument.ParseAsync(output);
        var content = Content(document);
        Assert.Equal("base64", content.GetProperty("encoding").GetString());
        Assert.Equal(bytes, content.GetProperty("text").GetBytesFromBase64());
    }

    [Fact]
    public async Task CancellationInterruptsPendingWriteWithoutFinishingDocument()
    {
        using var cancellation = new CancellationTokenSource();
        using var output = new PausedWriteStream();
        var export = HarHelper.WriteAsync(output, [CreateRequest(1)], redact: true, cancellationToken: cancellation.Token);
        try
        {
            await output.Started.Task.WaitAsync(TestTimeout);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => export.WaitAsync(TestTimeout));
            Assert.Equal(0, output.Length);
        }
        finally
        {
            output.Resume.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiskFailureSurfacesTheOriginalExceptionWithoutRetry(bool failOnFlush)
    {
        using var output = new DiskFullStream(failOnFlush);
        var requests = Enumerable.Range(1, 1000).Select(static id => CreateRequest(id));
        var error = await Assert.ThrowsAsync<IOException>(() => HarHelper.WriteAsync(output, requests, redact: true));
        Assert.Same(output.Error, error);
        if (failOnFlush)
        {
            Assert.True(output.Writes > 2);
            Assert.Equal(1, output.Flushes);
        }
        else
        {
            Assert.Equal(2, output.Writes);
            Assert.Equal(0, output.Flushes);
        }
    }

    private static JsonElement Content(JsonDocument document) => document.RootElement.GetProperty("log")
        .GetProperty("entries")[0].GetProperty("response").GetProperty("content");

    private static FileStream OpenTempHar() => new(Path.Combine(Path.GetTempPath(), $"ProxyGuy-test-{Guid.NewGuid():N}.har"),
        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024,
        FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);

    private static string Url(long id) => $"https://{(id % 2 == 0 ? FirstDomain : SecondDomain)}/request/{id}";

    private static RequestInfo CreateRequest(long id, long generation = 1)
    {
        var url = Url(id);
        return new RequestInfo
        {
            Sequence = id, Generation = generation, Url = url, Authority = TrafficAuthority.Parse(url),
            Method = id % 3 == 0 ? "POST" : "GET", Time = Started.AddTicks(id),
            Protocol = "HTTP/1.1", ResponseProtocol = "HTTP/1.1", StatusCode = 200, ReasonPhrase = "OK"
        };
    }

    private sealed class ScratchDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ProxyGuy-har-test-");
        internal BodyStorage OpenBodyStorage() => new(_directory.FullName, error => throw error);
        public void Dispose() => _directory.Delete(recursive: true);
    }

    private sealed class PausedWriteStream : MemoryStream
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Resume.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await base.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class DiskFullStream(bool failOnFlush) : MemoryStream
    {
        internal IOException Error { get; } = new("Simulated disk full", unchecked((int)0x80070070));
        internal int Writes { get; private set; }
        internal int Flushes { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writes++;
            return !failOnFlush && Writes >= 2 ? ValueTask.FromException(Error) : ValueTask.CompletedTask;
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Flushes++;
            return failOnFlush ? Task.FromException(Error) : Task.CompletedTask;
        }

        public override void Write(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Unexpected synchronous write.");
        public override void Flush() => throw new InvalidOperationException("Unexpected synchronous flush.");
    }
}
