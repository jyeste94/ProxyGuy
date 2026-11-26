using System.Buffers.Binary;
using System.Text;
using ProxyGuy.Helpers;
using ProxyGuy.Models;
using ProxyGuy.Services;
using Xunit;

namespace ProxyGuy.Tests;

public sealed class SessionArchiveTests
{
    [Fact]
    public async Task NativeArchiveRoundTripsRowsAndRawBodiesWithoutOriginalReferences()
    {
        await using var fixture = new BodyFixture();
        fixture.Storage.SetMemoryQuota(0);
        byte[] requestBytes = [0, 1, 255];
        var responseBytes = new byte[10_000];
        responseBytes[0] = 0x1F;
        responseBytes[1] = 0x8B;
        var response = await fixture.Storage.SaveAsync(73, 11, true,
            new CapturedBody { DeclaredBytes = responseBytes.Length, ContentType = "application/octet-stream", ContentEncoding = "gzip" },
            responseBytes);
        var original = Row() with
        {
            Revision = 7, IsPinned = true, Status = "Mocked", StatusCode = 202, ReasonPhrase = "Accepted",
            RequestHeaders = [new("X-Repeat", "first"), new("X-Repeat", "second"), new("Authorization", "sensitive")],
            ResponseHeaders = [new("Set-Cookie", "one=1"), new("Set-Cookie", "two=2")],
            RequestPayload = new CapturedBody
            {
                State = BodyState.Available, DeclaredBytes = 3, StoredBytes = 3,
                ContentType = "application/octet-stream", InlineBytes = requestBytes
            },
            ResponsePayload = response
        };

        using var archive = new MemoryStream();
        Assert.Equal(0, await SessionArchive.WriteAsync(archive, [original], default));
        Assert.NotNull(response.Path);
        var fileText = Encoding.UTF8.GetString(archive.ToArray());
        Assert.DoesNotContain("InlineBytes", fileText);
        Assert.DoesNotContain(Path.GetFileName(response.Path), fileText);
        Assert.DoesNotContain(fixture.Root, fileText);

        archive.Position = 0;
        using var input = new TrafficFileInput(fixture.Storage, 85, () => 99);
        await SessionArchive.ReadAsync(archive, input, default);
        var loaded = Assert.Single(input.Requests);
        Assert.Equal(99L, loaded.Sequence);
        Assert.Equal(85L, loaded.Generation);
        Assert.Equal(original.Revision, loaded.Revision);
        Assert.Equal(original.Time, loaded.Time);
        Assert.Equal(original.CompletedAt, loaded.CompletedAt);
        Assert.Equal(original.Duration, loaded.Duration);
        Assert.Equal(original.ConnectionId, loaded.ConnectionId);
        Assert.Equal(original.Status, loaded.Status);
        Assert.Equal(original.StatusCode, loaded.StatusCode);
        Assert.Equal(original.ReasonPhrase, loaded.ReasonPhrase);
        Assert.True(loaded.IsPinned);
        Assert.False(loaded.IsActive);
        Assert.Equal(original.RequestHeaders.ToArray(), loaded.RequestHeaders.ToArray());
        Assert.Equal(original.ResponseHeaders.ToArray(), loaded.ResponseHeaders.ToArray());
        Assert.Equal("gzip", loaded.ResponsePayload.ContentEncoding);
        Assert.Equal(responseBytes.Length, loaded.ResponsePayload.StoredBytes);
        Assert.NotEqual(response.Path, loaded.ResponsePayload.Path);
        Assert.Equal(requestBytes, ReadBytes(loaded.RequestPayload));
        Assert.Equal(responseBytes, ReadBytes(loaded.ResponsePayload));
    }

    [Fact]
    public async Task NativeArchiveRepresentsUnavailableBodiesWithoutInventingBytes()
    {
        await using var fixture = new BodyFixture();
        var original = Row() with
        {
            RequestPayload = new CapturedBody
            {
                State = BodyState.Available, DeclaredBytes = 10, StoredBytes = 10,
                Path = Path.Combine(fixture.Root, "missing.bin"), ContentType = "text/plain"
            },
            ResponsePayload = new CapturedBody { State = BodyState.QuotaExceeded, DeclaredBytes = 37 }
        };
        using var archive = new MemoryStream();
        Assert.Equal(2, await SessionArchive.WriteAsync(archive, [original], default));
        archive.Position = 0;
        using var input = new TrafficFileInput(fixture.Storage, 1, () => 2);
        await SessionArchive.ReadAsync(archive, input, default);
        var loaded = Assert.Single(input.Requests);
        Assert.Equal(2, input.UnavailableBodies);
        Assert.Equal(BodyState.ReadError, loaded.RequestPayload.State);
        Assert.Equal(10L, loaded.RequestPayload.DeclaredBytes);
        Assert.Equal("text/plain", loaded.RequestPayload.ContentType);
        Assert.Null(loaded.RequestPayload.StoredBytes);
        Assert.Null(BodyStorage.OpenRead(loaded.RequestPayload));
        Assert.Equal(BodyState.QuotaExceeded, loaded.ResponsePayload.State);
        Assert.Equal(37L, loaded.ResponsePayload.DeclaredBytes);
    }

    [Fact]
    public async Task MalformedArchiveReleasesStagedFilesWithoutChangingExistingTraffic()
    {
        await using var fixture = new BodyFixture();
        fixture.Storage.SetMemoryQuota(0);
        var session = new TrafficSession(fixture.Storage);
        var current = Row() with { Sequence = session.AllocateSequence(), Generation = session.Generation };
        Assert.True(session.Publish(current));
        var raw = new byte[10_000];
        var imported = Row() with
        {
            ResponsePayload = new CapturedBody { State = BodyState.Available, StoredBytes = raw.Length, InlineBytes = raw }
        };
        using var archive = new MemoryStream();
        await SessionArchive.WriteAsync(archive, [imported], default);
        archive.WriteByte(1);
        archive.Position = 0;
        string? path;
        using (var input = new TrafficFileInput(fixture.Storage, session.Generation, session.AllocateSequence))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => SessionArchive.ReadAsync(archive, input, default));
            path = Assert.Single(input.Requests).ResponsePayload.Path;
            Assert.True(File.Exists(path));
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (File.Exists(path)) await Task.Delay(10, timeout.Token);
        Assert.Same(current, Assert.Single(session.Snapshot()));
    }

    [Fact]
    public async Task RejectsExcessiveNativeRowLengthAndHonorsCancellation()
    {
        await using var fixture = new BodyFixture();
        using var archive = new MemoryStream();
        await SessionArchive.WriteAsync(archive, [], default);
        var bytes = archive.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(bytes.Length - sizeof(int)), int.MaxValue);
        using var excessive = new MemoryStream(bytes);
        using var input = new TrafficFileInput(fixture.Storage, 1, () => 2);
        await Assert.ThrowsAsync<InvalidDataException>(() => SessionArchive.ReadAsync(excessive, input, default));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SessionArchive.ReadAsync(archive, input, canceled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SessionArchive.WriteAsync(archive, [], canceled.Token));
        Assert.Empty(input.Requests);
    }

    [Fact]
    public async Task HarImportsRepeatedHeadersTimingsAndBoundedTextAndBinaryBodies()
    {
        const string har = """
            {"log":{"version":"1.2","entries":[
              {"startedDateTime":"2025-05-01T10:00:00.000-04:00","time":40,
               "request":{"method":"POST","url":"https://example.test:8443/p?a=1","httpVersion":"HTTP/2","bodySize":1,
                          "headers":[{"name":"X-Repeat","value":"a"},{"name":"x-repeat","value":"b"}],
                          "postData":{"mimeType":"text/plain; charset=iso-8859-1","text":"é"}},
               "response":{"status":201,"statusText":"Created","httpVersion":"HTTP/2","bodySize":3,
                           "content":{"mimeType":"application/octet-stream","size":3,"encoding":"base64","text":"AAH/"}},
               "timings":{"blocked":1,"dns":-1,"connect":3,"ssl":2,"send":4,"wait":10,"receive":22}},
              {"startedDateTime":"2025-05-01T14:00:00Z",
               "request":{"method":"GET","url":"https://example.test/", "bodySize":0},
               "response":{"status":200,"bodySize":120,"headers":[{"name":"Content-Encoding","value":"gzip"}],
                           "content":{"size":250,"mimeType":"text/plain","text":"decoded rather than wire bytes"}}}
            ]}}
            """;
        await using var fixture = new BodyFixture();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(har));
        long next = 10;
        using var input = new TrafficFileInput(fixture.Storage, 44, () => ++next);
        await HarImport.ReadAsync(stream, input, default);
        var first = input.Requests[0];
        var second = input.Requests[1];
        Assert.Equal(11L, first.Sequence);
        Assert.Equal(12L, second.Sequence);
        Assert.Equal(44L, first.Generation);
        Assert.Equal(new DateTime(2025, 5, 1, 14, 0, 0, DateTimeKind.Utc), first.Time);
        Assert.Equal(TimeSpan.FromMilliseconds(18), first.Ttfb);
        Assert.Equal(TimeSpan.FromMilliseconds(40), first.Duration);
        Assert.Equal("example.test:8443", first.Domain);
        Assert.Equal("a", first.RequestHeaders[0].Value);
        Assert.Equal("x-repeat", first.RequestHeaders[1].Key);
        Assert.Equal("b", first.RequestHeaders[1].Value);
        Assert.Equal("Created", first.ReasonPhrase);
        Assert.Equal("Completed", first.Status);
        Assert.False(first.IsActive);
        Assert.Equal(new byte[] { 233 }, ReadBytes(first.RequestPayload));
        Assert.Equal(new byte[] { 0, 1, 255 }, ReadBytes(first.ResponsePayload));
        Assert.Equal(BodyState.Omitted, second.ResponsePayload.State);
        Assert.Equal(120L, second.ResponsePayload.DeclaredBytes);
        Assert.Equal(1, input.UnavailableBodies);
    }

    [Fact]
    public async Task RejectsHarOverEntryOrFileLimitsBeforeStaging()
    {
        await using var fixture = new BodyFixture();
        using var input = new TrafficFileInput(fixture.Storage, 1, () => throw new InvalidOperationException("Unexpected staging"));
        var har = new StringBuilder("{\"log\":{\"version\":\"1.2\",\"entries\":[");
        for (var i = 0; i < TrafficFileInput.MaxEntries; i++) har.Append("null,");
        har.Append("null]}}");
        using var largeCount = new MemoryStream(Encoding.UTF8.GetBytes(har.ToString()));
        await Assert.ThrowsAsync<InvalidDataException>(() => HarImport.ReadAsync(largeCount, input, default));
        using var largeFile = new OversizedHar();
        await Assert.ThrowsAsync<InvalidDataException>(() => HarImport.ReadAsync(largeFile, input, default));
        Assert.Empty(input.Requests);
    }

    private static byte[] ReadBytes(CapturedBody body)
    {
        using var stream = BodyStorage.OpenRead(body)!;
        var bytes = new byte[body.StoredBytes!.Value];
        stream.ReadExactly(bytes);
        Assert.Equal(-1, stream.ReadByte());
        return bytes;
    }

    private static RequestInfo Row() => new()
    {
        Sequence = 11, Generation = 73, Time = new DateTime(2025, 5, 1, 14, 0, 0, DateTimeKind.Utc),
        CompletedAt = new DateTime(2025, 5, 1, 14, 0, 1, DateTimeKind.Utc), Duration = TimeSpan.FromSeconds(1),
        Url = "https://example.test/", Authority = TrafficAuthority.Parse("https://example.test/"), Method = "POST",
        ConnectionId = Guid.NewGuid(), IsActive = false
    };

    private sealed class OversizedHar : MemoryStream
    {
        public override long Length => HarImport.MaxFileBytes + 1;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The oversized file should not be read.");
    }

    private sealed class BodyFixture : IAsyncDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), $"ProxyGuy-archive-test-{Guid.NewGuid():N}");
        internal BodyStorage Storage { get; }

        internal BodyFixture() => Storage = new BodyStorage(Root, ex => throw new InvalidOperationException("Body storage error", ex));

        public async ValueTask DisposeAsync()
        {
            await Storage.DisposeAsync();
            Directory.Delete(Root, recursive: true);
        }
    }
}
