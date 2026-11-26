using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace ProxyGuy.Models.Har;

// HAR 1.2 Spec Models

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(HarEntry))]
internal sealed partial class HarJsonContext : JsonSerializerContext
{
}

public class HarEntry
{
    [JsonPropertyName("startedDateTime")]
    public string StartedDateTime { get; set; } = string.Empty;

    [JsonPropertyName("time")]
    public double Time { get; set; }

    [JsonPropertyName("request")]
    public required HarRequest Request { get; init; }

    [JsonPropertyName("response")]
    public required HarResponse Response { get; init; }

    [JsonPropertyName("cache")]
    public HarCache Cache { get; set; } = new();

    [JsonPropertyName("timings")]
    public required HarTimings Timings { get; init; }
}

public class HarRequest
{
    [JsonPropertyName("method")]
    public string Method { get; set; } = "GET";

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("httpVersion")]
    public string HttpVersion { get; set; } = "HTTP/1.1";

    [JsonPropertyName("cookies")]
    public List<HarCookie> Cookies { get; set; } = new();

    [JsonPropertyName("headers")]
    public List<HarHeader> Headers { get; set; } = new();

    [JsonPropertyName("queryString")]
    public List<HarQueryParam> QueryString { get; set; } = new();

    [JsonPropertyName("postData")]
    public HarPostData? PostData { get; set; }

    [JsonPropertyName("headersSize")]
    public int HeadersSize { get; set; } = -1;

    [JsonPropertyName("bodySize")]
    public long BodySize { get; set; } = -1;

    [JsonPropertyName("comment")]
    public string? Comment { get; set; }

    // HAR 1.2 has no standard representation for a binary request body.
    [JsonPropertyName("_bodyBase64")]
    public string? BodyBase64 { get; set; }
}

public class HarResponse
{
    [JsonPropertyName("status")]
    public int Status { get; set; }

    [JsonPropertyName("statusText")]
    public string StatusText { get; set; } = string.Empty;

    [JsonPropertyName("httpVersion")]
    public string HttpVersion { get; set; } = "HTTP/1.1";

    [JsonPropertyName("cookies")]
    public List<HarCookie> Cookies { get; set; } = new();

    [JsonPropertyName("headers")]
    public List<HarHeader> Headers { get; set; } = new();

    [JsonPropertyName("content")]
    public HarContent Content { get; set; } = new();

    [JsonPropertyName("redirectURL")]
    public string RedirectURL { get; set; } = string.Empty;

    [JsonPropertyName("headersSize")]
    public int HeadersSize { get; set; } = -1;

    [JsonPropertyName("bodySize")]
    public long BodySize { get; set; } = -1;
}

public class HarCookie
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public string Value { get; set; } = string.Empty;
}

public class HarHeader
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public string Value { get; set; } = string.Empty;
}

public class HarQueryParam
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public string Value { get; set; } = string.Empty;
}

public class HarPostData
{
    [JsonPropertyName("mimeType")]
    public string MimeType { get; set; } = string.Empty;

    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;
}

public class HarContent
{
    [JsonPropertyName("size")]
    public long Size { get; set; } = -1;

    [JsonPropertyName("mimeType")]
    public string MimeType { get; set; } = string.Empty;

    [JsonPropertyName("text")]
    public string? Text { get; set; }

    [JsonPropertyName("encoding")]
    public string? Encoding { get; set; }

    [JsonPropertyName("comment")]
    public string? Comment { get; set; }
}

public class HarCache
{
}

public class HarTimings
{
    [JsonPropertyName("send")]
    public double Send { get; set; } = 0;

    [JsonPropertyName("wait")]
    public double Wait { get; set; } = 0;

    [JsonPropertyName("receive")]
    public double Receive { get; set; } = 0;
}
