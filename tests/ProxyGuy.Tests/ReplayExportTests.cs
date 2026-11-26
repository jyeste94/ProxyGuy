using System.Text;
using System.Text.Json;
using ProxyGuy.Helpers;
using ProxyGuy.Models;
using Xunit;

namespace ProxyGuy.Tests;

public sealed class ReplayExportTests
{
    [Fact]
    public async Task PreservesTextBodiesOnGetAndDoesNotReuseHopByHopHeaders()
    {
        const string original = " '@value\n";
        var info = Request(Body(Encoding.UTF8.GetBytes(original), "text/plain")) with
        {
            RequestHeaders = [new("Content-Length", "9"), new("Transfer-Encoding", "chunked"),
                new("Proxy-Authorization", "hop-credential"), new("X-Custom", "'quoted'")]
        };

        var curl = await CurlHelper.GenerateCurlAsync(info);
        Assert.Contains("--request 'GET'", curl);
        Assert.Contains("--data-raw ' '\\''@value\n'", curl);
        Assert.DoesNotContain("hop-credential", curl);
        Assert.DoesNotContain("Content-Length", curl);
        Assert.DoesNotContain("Transfer-Encoding", curl);

        using var output = new MemoryStream();
        await PostmanHelper.WriteAsync(output, [info]);
        output.Position = 0;
        using var collection = await JsonDocument.ParseAsync(output);
        var request = collection.RootElement.GetProperty("item")[0].GetProperty("request");
        Assert.Equal(info.Url, request.GetProperty("url").GetString());
        Assert.Equal(original, request.GetProperty("body").GetProperty("raw").GetString());
        Assert.Equal(1, request.GetProperty("header").GetArrayLength());
    }

    [Fact]
    public async Task StreamsLargeCurlBodiesThroughStdinWithoutSplittingSurrogatePairs()
    {
        const string surrogatePair = "\U00010400";
        var text = new string('a', 4095) + surrogatePair + new string('z', 32 * 1024);
        var curl = await CurlHelper.GenerateCurlAsync(Request(Body(Encoding.UTF8.GetBytes(text), "text/plain")));
        Assert.StartsWith("printf '%s'", curl);
        Assert.Contains(surrogatePair, curl);
        Assert.Contains("--data-binary @-", curl);
    }

    [Fact]
    public async Task RejectsReplayWhenTheBodyIsNotCapturedYetOrWasOmitted()
    {
        var pending = Request(default) with { RequestHeaders = [new("Content-Length", "10")] };
        var omitted = Request(new CapturedBody { State = BodyState.QuotaExceeded, DeclaredBytes = 10 });
        var truncated = Request(Body([1, 2], "application/octet-stream") with
        {
            State = BodyState.Truncated, DeclaredBytes = 10
        });

        foreach (var info in new[] { pending, omitted, truncated })
        {
            var curlError = await Assert.ThrowsAsync<InvalidOperationException>(() => CurlHelper.GenerateCurlAsync(info));
            Assert.Contains("incomplete data", curlError.Message);
            using var output = new MemoryStream();
            var postmanError = await Assert.ThrowsAsync<InvalidOperationException>(() => PostmanHelper.WriteAsync(output, [info]));
            Assert.Contains("cannot be replayed", postmanError.Message);
        }
    }

    [Theory]
    [InlineData("application/octet-stream", 255)]
    [InlineData("text/plain", 255)]
    [InlineData("text/plain", 0)]
    public async Task CurlPreservesBinaryReplayWhilePostmanRefusesUnrepresentableText(string mimeType, int value)
    {
        var info = Request(Body([(byte)value], mimeType));
        var curl = await CurlHelper.GenerateCurlAsync(info);
        Assert.Contains($"'{Convert.ToBase64String([(byte)value])}'", curl);
        Assert.Contains(" | base64 -d | ", curl);
        Assert.Contains("--data-binary @-", curl);
        using var output = new MemoryStream();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PostmanHelper.WriteAsync(output, [info]));
        Assert.Contains("cannot be replayed", error.Message);
    }

    [Fact]
    public async Task EncodedReplayKeepsContentEncodingAndTheOriginalBinaryPayload()
    {
        byte[] wire = [0x1f, 0x8b, 0x08, 0x00];
        var info = Request(Body(wire, "text/plain") with { ContentEncoding = "gzip" });
        var curl = await CurlHelper.GenerateCurlAsync(info);
        Assert.Contains($"'{Convert.ToBase64String(wire)}'", curl);
        Assert.Contains("--header 'Content-Encoding: gzip'", curl);
    }

    private static RequestInfo Request(CapturedBody body)
    {
        const string url = "https://example.test:8443/path?k=one&k=two";
        return new RequestInfo
        {
            Sequence = 1, Generation = 1, Time = DateTime.UtcNow, Method = "GET", Url = url,
            Authority = TrafficAuthority.Parse(url), RequestPayload = body
        };
    }

    private static CapturedBody Body(byte[] bytes, string mimeType) => new()
    {
        State = BodyState.Available, InlineBytes = bytes, DeclaredBytes = bytes.Length, StoredBytes = bytes.Length, ContentType = mimeType
    };
}
