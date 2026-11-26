using System.IO.Compression;
using System.Text;
using ProxyGuy.Helpers;
using ProxyGuy.Models;
using ProxyGuy.Services;
using Xunit;

namespace ProxyGuy.Tests;

public sealed class BodyCaptureTests
{
    [Theory]
    [InlineData("application/hal+json; charset=utf-8", true)]
    [InlineData("application/xml", true)]
    [InlineData("application/xhtml+xml", true)]
    [InlineData("Text/HTML", false)]
    [InlineData("text/css", false)]
    [InlineData("application/x-www-form-urlencoded", true)]
    [InlineData("multipart/form-data; boundary=test", false)]
    [InlineData("image/svg+xml", true)]
    [InlineData("application/jsonx", false)]
    [InlineData(null, false)]
    public void TextPolicyHonorsMediaTypesAndExclusions(string? type, bool capture)
    {
        var options = new BodyCaptureOptions { ExcludedMediaTypes = ["text/*"] };
        var body = new CapturedBody { State = BodyState.Omitted, ContentType = type };
        Assert.Equal(capture ? BodyState.Loading : BodyState.Omitted, BodyStorage.ApplyPolicy(body, options).State);
        Assert.Equal(BodyState.Loading, BodyStorage.ApplyPolicy(body, new() { Mode = BodyCaptureMode.All }).State);
        Assert.Equal(BodyState.Omitted, BodyStorage.ApplyPolicy(body, new() { Mode = BodyCaptureMode.MetadataOnly }).State);
    }

    [Fact]
    public async Task CapturesOnlyPayloadBytesFromBorrowedSlicesAndTracksTheCompleteObservedLength()
    {
        await using var store = CreateStorage();
        store.SetMemoryQuota(0);
        var body = TextBody();
        using var capture = Assert.IsType<BodyStorage.Capture>(store.StartCapture(ref body,
            new() { MaxWireBytes = 5 }, default, default));
        Assert.Equal(BodyState.Loading, body.State);
        byte[] reused = [99, 1, 2, 3, 98];
        capture.Append(reused.AsSpan(1, 3));
        reused.AsSpan(1, 3).Fill(4);
        capture.Append(reused.AsSpan(1, 3));
        capture.Append(new byte[2048]);
        var captured = await capture.CompleteAsync(1, 1, true);
        Assert.Equal(BodyState.Truncated, captured.State);
        Assert.False(captured.IsAvailable);
        Assert.True(captured.HasStoredBytes);
        Assert.Equal(2054L, captured.ObservedBytes);
        Assert.Equal(5, captured.StoredBytes);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 4 }, await ReadWireAsync(captured));
        Assert.Equal(0L, store.StagedBytes);
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("deflate-zlib")]
    [InlineData("deflate-raw")]
    [InlineData("br")]
    public async Task CompressedTextPreviewIsBoundedWithoutChangingWireBytes(string coding)
    {
        await using var store = CreateStorage();
        var source = Encoding.UTF8.GetBytes(new string('é', 16384));
        using var compressed = new MemoryStream();
        using (Stream encoder = coding switch
        {
            "gzip" => new GZipStream(compressed, CompressionMode.Compress, leaveOpen: true),
            "deflate-zlib" => new ZLibStream(compressed, CompressionMode.Compress, leaveOpen: true),
            "deflate-raw" => new DeflateStream(compressed, CompressionMode.Compress, leaveOpen: true),
            _ => new BrotliStream(compressed, CompressionMode.Compress, leaveOpen: true)
        })
        {
            encoder.Write(source);
        }

        var wire = compressed.ToArray();
        var transfer = TextBody() with { ContentEncoding = coding.StartsWith("deflate") ? "deflate" : coding };
        using var capture = Assert.IsType<BodyStorage.Capture>(store.StartCapture(ref transfer,
            new() { MaxDecodedBytes = 31 }, default, default));
        capture.Append(wire.AsSpan(0, 3));
        capture.Append(wire.AsSpan(3));
        var captured = await capture.CompleteAsync(1, 2, true);
        Assert.True(captured.IsAvailable);
        Assert.Equal(wire, await ReadWireAsync(captured));
        var preview = await BodyStorage.LoadTextPreviewAsync(captured);
        Assert.True(preview.IsTruncated);
        Assert.Equal(new string('é', 15), preview.Text);
        await Assert.ThrowsAsync<IOException>(() => BodyStorage.LoadTextAsync(captured));
    }

    [Fact]
    public async Task UnsupportedCodingKeepsBytesAndCannotMasqueradeAsText()
    {
        await using var store = CreateStorage();
        var body = await store.SaveAsync(1, 3, true, TextBody() with { ContentEncoding = "gzip, br" }, [10, 20]);
        Assert.True(body.IsAvailable);
        Assert.Equal(new byte[] { 10, 20 }, await ReadWireAsync(body));
        await Assert.ThrowsAsync<NotSupportedException>(() => BodyStorage.LoadTextPreviewAsync(body));
    }

    [Fact]
    public async Task EmptyUnknownLengthAndFailedFixedLengthAreDistinguished()
    {
        await using var store = CreateStorage();
        var unknown = TextBody();
        using var empty = Assert.IsType<BodyStorage.Capture>(store.StartCapture(ref unknown, new(), default, default));
        var result = await empty.CompleteAsync(1, 4, true);
        Assert.Equal(BodyState.Empty, result.State);
        Assert.Equal(0L, result.ObservedBytes);
        Assert.Empty(await ReadWireAsync(result));

        var fixedLength = TextBody() with { DeclaredBytes = 12 };
        using var shortRead = Assert.IsType<BodyStorage.Capture>(store.StartCapture(ref fixedLength, new(), default, default));
        shortRead.Append("short"u8);
        result = await shortRead.CompleteAsync(1, 5, false);
        Assert.Equal(BodyState.Truncated, result.State);
        Assert.Null(result.ObservedBytes);
        Assert.Equal(12L, result.DeclaredBytes);
        Assert.Equal("short", (await BodyStorage.LoadTextPreviewAsync(result)).Text);
    }

    [Fact]
    public async Task ClearingAnActiveEntryCancelsCapturesAndReleasesItsInFlightSlot()
    {
        await using var store = CreateStorage();
        var traffic = new TrafficSession(store);
        var options = new BodyCaptureOptions { MaxInFlight = 1 };
        var info = new RequestInfo
        {
            Generation = traffic.Generation, Sequence = 1, Time = DateTime.UtcNow, Method = "POST",
            Url = "http://localhost/", Authority = TrafficAuthority.Parse("http://localhost/")
        };
        Assert.True(traffic.Publish(info));
        var token = traffic.CaptureLifetime(info.Generation, info.Sequence);
        var first = TextBody();
        using var capture = Assert.IsType<BodyStorage.Capture>(store.StartCapture(ref first, options, default, token));
        capture.Append("staged"u8);
        var busy = TextBody();
        Assert.Null(store.StartCapture(ref busy, options, default, default));
        Assert.Equal(BodyState.Busy, busy.State);
        traffic.Clear();
        Assert.True(token.IsCancellationRequested);
        Assert.False(traffic.Publish(info with { Revision = 1 }));
        Assert.Equal(BodyState.ReadError, (await capture.CompleteAsync(info.Generation, info.Sequence, false)).State);
        // Complete and cancellation can race; Dispose drains the registered owning callback.
        capture.Dispose();
        Assert.Equal(0L, store.StagedBytes);
        var next = TextBody();
        using var nextCapture = Assert.IsType<BodyStorage.Capture>(store.StartCapture(ref next, options, default, default));
    }

    [Fact]
    public async Task RetainedMemoryQuotaSpillsToDiskAndReleasesOnEviction()
    {
        await using var store = CreateStorage();
        store.SetMemoryQuota(4);
        store.SetQuota(4);
        var inline = await store.SaveAsync(1, 1, true, TextBody(), [1, 2, 3, 4]);
        var disk = await store.SaveAsync(1, 2, true, TextBody(), [5, 6, 7, 8]);
        var omitted = await store.SaveAsync(1, 3, true, TextBody(), [9]);
        Assert.NotNull(inline.InlineBytes);
        Assert.NotNull(disk.Path);
        Assert.Equal(BodyState.QuotaExceeded, omitted.State);
        Assert.Equal(4L, store.RetainedMemoryBytes);
        Assert.Equal(4L, store.ReservedBytes);
        store.Release(inline);
        Assert.Equal(0L, store.RetainedMemoryBytes);
        var newInline = await store.SaveAsync(1, 4, true, TextBody(), [9]);
        Assert.NotNull(newInline.InlineBytes);
    }

    private static CapturedBody TextBody() => new() { State = BodyState.Omitted, ContentType = "text/plain; charset=utf-8" };

    private static BodyStorage CreateStorage() => new(Path.Combine(Path.GetTempPath(), "ProxyGuy-body-tests"), _ => { });

    private static async Task<byte[]> ReadWireAsync(CapturedBody body)
    {
        await using var source = BodyStorage.OpenRead(body)!;
        var result = new byte[body.StoredBytes!.Value];
        await source.ReadExactlyAsync(result);
        return result;
    }
}
