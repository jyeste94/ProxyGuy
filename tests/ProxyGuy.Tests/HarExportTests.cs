using System.Text;
using System.Text.Json;
using ProxyGuy.Helpers;
using ProxyGuy.Models;
using Xunit;

namespace ProxyGuy.Tests;

public sealed class HarExportTests
{
    [Fact]
    public async Task RedactedHarOmitsCredentialsAndBodiesFromEveryRepresentation()
    {
        const string url = "https://private-user:private-password@example.test:8443/path?private-query=private-value#private-fragment";
        var info = Request(url) with
        {
            RequestHeaders = [new("Authorization", "private-auth"), new("Cookie", "id=private-cookie"), new("X-Custom", "private-custom")],
            ResponseHeaders = [new("Set-Cookie", "id=private-setcookie; Secure"), new("Location", "/login?code=private-redirect")],
            ReasonPhrase = "private-reason",
            RequestPayload = Body(Encoding.UTF8.GetBytes("private-request"), "text/private-request-type"),
            ResponsePayload = Body(Encoding.UTF8.GetBytes("private-response"), "text/private-response-type")
        };

        using var stream = new MemoryStream();
        await HarHelper.WriteAsync(stream, [info], redact: true);
        Assert.DoesNotContain("private-", Encoding.UTF8.GetString(stream.ToArray()));

        stream.Position = 0;
        using var har = await JsonDocument.ParseAsync(stream);
        var entry = Entry(har);
        var request = entry.GetProperty("request");
        var response = entry.GetProperty("response");
        Assert.Equal("https://example.test:8443/path", request.GetProperty("url").GetString());
        Assert.Equal("POST", request.GetProperty("method").GetString());
        Assert.Equal(15, request.GetProperty("bodySize").GetInt64());
        Assert.Equal(302, response.GetProperty("status").GetInt32());
        Assert.Equal(16, response.GetProperty("content").GetProperty("size").GetInt64());
        Assert.Equal(0, request.GetProperty("queryString").GetArrayLength());
        Assert.False(request.TryGetProperty("postData", out _));
        Assert.False(response.GetProperty("content").TryGetProperty("text", out _));
    }

    [Fact]
    public async Task FullHarPreservesOrderedHeadersCookiesTimingsAndBodyByteCounts()
    {
        const string url = "https://example.test:8443/path?k=first&k=second%3Dvalue";
        byte[] binary = [0, 1, 255];
        var info = Request(url) with
        {
            RequestHeaders = [new("Cookie", "session=a==; theme=light"), new("X-Custom", "one"), new("X-Custom", "two")],
            ResponseHeaders = [new("Set-Cookie", "auth=b==; HttpOnly"), new("Set-Cookie", "other=c; Secure"), new("Location", "/next?k=full")],
            RequestPayload = Body(Encoding.UTF8.GetBytes("é"), "text/plain; charset=utf-8"),
            ResponsePayload = Body(binary, "application/octet-stream")
        };

        using var stream = new MemoryStream();
        await HarHelper.WriteAsync(stream, [info], redact: false);
        stream.Position = 0;
        using var har = await JsonDocument.ParseAsync(stream);
        Assert.Equal("1.2", har.RootElement.GetProperty("log").GetProperty("version").GetString());
        var entry = Entry(har);
        Assert.Equal(info.Time, entry.GetProperty("startedDateTime").GetDateTime());
        Assert.Equal(50, entry.GetProperty("time").GetDouble());
        Assert.Equal(30, entry.GetProperty("timings").GetProperty("wait").GetDouble());
        Assert.Equal(20, entry.GetProperty("timings").GetProperty("receive").GetDouble());

        var request = entry.GetProperty("request");
        Assert.Equal(url, request.GetProperty("url").GetString());
        Assert.Equal("HTTP/1.1", request.GetProperty("httpVersion").GetString());
        Assert.Equal("a==", request.GetProperty("cookies")[0].GetProperty("value").GetString());
        Assert.Equal("first", request.GetProperty("queryString")[0].GetProperty("value").GetString());
        Assert.Equal("second=value", request.GetProperty("queryString")[1].GetProperty("value").GetString());
        Assert.Equal("one", request.GetProperty("headers")[1].GetProperty("value").GetString());
        Assert.Equal("two", request.GetProperty("headers")[2].GetProperty("value").GetString());
        Assert.Equal("é", request.GetProperty("postData").GetProperty("text").GetString());
        Assert.Equal(2, request.GetProperty("bodySize").GetInt64());

        var response = entry.GetProperty("response");
        Assert.Equal("HTTP/2", response.GetProperty("httpVersion").GetString());
        Assert.Equal("Found", response.GetProperty("statusText").GetString());
        Assert.Equal("/next?k=full", response.GetProperty("redirectURL").GetString());
        Assert.Equal("b==", response.GetProperty("cookies")[0].GetProperty("value").GetString());
        Assert.Equal("other", response.GetProperty("cookies")[1].GetProperty("name").GetString());
        Assert.Equal("auth=b==; HttpOnly", response.GetProperty("headers")[0].GetProperty("value").GetString());
        Assert.Equal("other=c; Secure", response.GetProperty("headers")[1].GetProperty("value").GetString());
        var content = response.GetProperty("content");
        Assert.Equal(3, content.GetProperty("size").GetInt64());
        Assert.Equal("base64", content.GetProperty("encoding").GetString());
        Assert.Equal(binary, content.GetProperty("text").GetBytesFromBase64());
    }

    [Fact]
    public async Task MissingOrEvictedBodiesAreNotExportedAsEmptyContent()
    {
        var info = Request("http://example.test/path") with
        {
            RequestPayload = new CapturedBody { State = BodyState.Omitted, DeclaredBytes = 4_294_967_296 },
            ResponsePayload = new CapturedBody
            {
                State = BodyState.Available, DeclaredBytes = 100, StoredBytes = 100, ContentType = "text/plain",
                Path = Path.Combine(Path.GetTempPath(), $"ProxyGuy-missing-{Guid.NewGuid():N}")
            }
        };

        using var stream = new MemoryStream();
        await HarHelper.WriteAsync(stream, [info], redact: false);
        stream.Position = 0;
        using var har = await JsonDocument.ParseAsync(stream);
        var request = Entry(har).GetProperty("request");
        Assert.False(request.TryGetProperty("postData", out _));
        Assert.Contains("not captured", request.GetProperty("comment").GetString());
        Assert.Equal(4_294_967_296L, request.GetProperty("bodySize").GetInt64());
        var content = Entry(har).GetProperty("response").GetProperty("content");
        Assert.False(content.TryGetProperty("text", out _));
        Assert.Contains("no longer retained", content.GetProperty("comment").GetString());
    }

    [Fact]
    public async Task WritesBatchesBeforeConsumingTheWholeSnapshotAndHonorsCancellation()
    {
        using var stream = new MemoryStream();
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            HarHelper.WriteAsync(stream, Requests(), redact: true, cancellation.Token));

        IEnumerable<RequestInfo> Requests()
        {
            var request = Request("https://example.test/entry");
            for (var i = 0; i < 1000; i++)
            {
                yield return request;
                if (stream.Length == 0) continue;
                cancellation.Cancel();
                yield return request;
                throw new InvalidOperationException("The cancelled export must not enumerate additional requests.");
            }
            throw new InvalidOperationException("The exporter buffered the entire snapshot without a destination write.");
        }
    }

    private static RequestInfo Request(string url) => new()
    {
        Sequence = 1, Generation = 1, Method = "POST", Url = url, Authority = TrafficAuthority.Parse(url),
        Time = new DateTime(2026, 10, 15, 12, 30, 0, DateTimeKind.Utc), Protocol = "HTTP/1.1", ResponseProtocol = "HTTP/2",
        Ttfb = TimeSpan.FromMilliseconds(30), Duration = TimeSpan.FromMilliseconds(50), StatusCode = 302, ReasonPhrase = "Found"
    };

    private static CapturedBody Body(byte[] bytes, string mimeType) => new()
    {
        State = BodyState.Available, DeclaredBytes = bytes.Length, StoredBytes = bytes.Length,
        ContentType = mimeType, InlineBytes = bytes
    };

    private static JsonElement Entry(JsonDocument har) => har.RootElement.GetProperty("log").GetProperty("entries")[0];
}
