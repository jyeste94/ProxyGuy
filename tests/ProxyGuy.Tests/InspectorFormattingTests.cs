using ProxyGuy.Helpers;
using ProxyGuy.Models;
using Xunit;

namespace ProxyGuy.Tests;

public sealed class InspectorFormattingTests
{
    [Fact]
    public void RawKeepsMessageLinesAndOrderedDuplicateHeaders()
    {
        var exchange = Snapshot() with
        {
            StatusCode = 206,
            ResponseProtocol = "HTTP/1.0",
            ReasonPhrase = "Custom reason",
            RequestHeaders = [new("X-Repeat", "one"), new("X-Repeat", "two")],
            ResponseHeaders = [new("Set-Cookie", "id=one"), new("Set-Cookie", "id=two")]
        };

        Assert.Equal("POST /test?x=1&x=%32&flag HTTP/1.1\r\nX-Repeat: one\r\nX-Repeat: two\r\n\r\n",
            InspectorFormatting.RawHead(exchange, response: false));
        Assert.Equal("HTTP/1.0 206 Custom reason\r\nSet-Cookie: id=one\r\nSet-Cookie: id=two\r\n\r\n",
            InspectorFormatting.RawHead(exchange, response: true));
        Assert.Empty(InspectorFormatting.RawHead(Snapshot(), response: true));
        Assert.Equal(new KeyValuePair<string, string>[] { new("x", "1"), new("x", "2"), new("flag", "") },
            TrafficAuthority.ParseQuery(exchange.Authority.Path));
    }

    [Theory]
    [InlineData("https://[2001:db8::1]:8443/", "[2001:db8::1]:8443")]
    [InlineData("https://example.test:443/", "example.test:443")]
    public void ConnectReconstructsTheAuthorityFormTarget(string url, string target)
    {
        var exchange = Snapshot() with
        {
            Method = "CONNECT",
            Url = url,
            Authority = TrafficAuthority.Parse(url)
        };

        Assert.Equal($"CONNECT {target} HTTP/1.1\r\n\r\n", InspectorFormatting.RawHead(exchange, response: false));
    }

    [Fact]
    public void CookiesKeepDuplicateNamesAndDoNotSplitResponseExpiresDates()
    {
        KeyValuePair<string, string>[] request = [new("cookie", "id=one; id=two; encoded=a=b"), new("Cookie", "id=three")];
        KeyValuePair<string, string>[] response =
        [
            new("Set-Cookie", "id=one; Expires=Wed, 09 Jun 2027 10:18:14 GMT; Secure"),
            new("set-cookie", "id=two; Path=/test")
        ];

        Assert.Equal(new KeyValuePair<string, string>[] { new("id", "one"), new("id", "two"), new("encoded", "a=b"), new("id", "three") },
            InspectorFormatting.Cookies(request, response: false));
        Assert.Equal(new KeyValuePair<string, string>[] { new("id", "one; Expires=Wed, 09 Jun 2027 10:18:14 GMT; Secure"), new("id", "two; Path=/test") },
            InspectorFormatting.Cookies(response, response: true));
    }

    [Fact]
    public void PrettyJsonFallsBackWhenInputIsInvalidOrExceedsBounds()
    {
        var body = new CapturedBody { ContentType = "application/json" };
        Assert.True(InspectorFormatting.TryPrettyJson("{\"a\":1}", body, out var formatted));
        Assert.Contains("\"a\": 1", formatted);

        var excessOutput = "[" + string.Join(",", Enumerable.Repeat("0", 20_000)) + "]";
        string[] fallback = ["{\"bad\":}", new string('[', 30) + "0" + new string(']', 30), new string(' ', 65_537) + "{}", excessOutput];
        foreach (var original in fallback)
        {
            Assert.False(InspectorFormatting.TryPrettyJson(original, body, out var text));
            Assert.Same(original, text);
        }
    }

    [Fact]
    public void HexPreviewUsesByteOffsetsAndPrintableAscii()
    {
        byte[] bytes = [0x41, 0x0A, 0x7F, 0xFF, 0x2E, 0x22, 0x20, 0x7E, 0, 0, 0, 0, 0, 0, 0, 0, 0x5A];
        var lines = InspectorFormatting.Hex(bytes).Split('\n');

        Assert.StartsWith("00000000  41 0A 7F FF", lines[0]);
        Assert.EndsWith("|A....\" ~........|", lines[0]);
        Assert.StartsWith("00000010  5A ", lines[1]);
        Assert.EndsWith("|Z|", lines[1]);
    }

    private static RequestInfo Snapshot()
    {
        const string url = "https://example.test/test?x=1&x=%32&flag";
        return new()
        {
            Sequence = 1, Generation = 1, Time = DateTime.UnixEpoch, Method = "POST", Url = url,
            Authority = TrafficAuthority.Parse(url), Protocol = "HTTP/1.1"
        };
    }
}
