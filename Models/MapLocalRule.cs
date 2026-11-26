using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace ProxyGuy.Models;

public sealed record MapLocalRule
{
    public string Id { get; init; } = Guid.NewGuid().ToString();
    public bool IsEnabled { get; init; } = true;
    public string Name { get; init; } = "New Rule";
    public string UrlPattern { get; init; } = string.Empty;
    public string LocalFilePath { get; init; } = string.Empty;
    public int StatusCode { get; init; } = 200;
    public int Priority { get; init; }
    public string Method { get; init; } = "*";
    public string ContentTypeOverride { get; init; } = string.Empty;
    public string ResponseHeadersText { get; init; } = string.Empty;

    [JsonIgnore]
    public string ContentType { get; internal init; } = "application/octet-stream";

    [JsonIgnore]
    public IReadOnlyList<KeyValuePair<string, string>> ResponseHeaders { get; internal init; } =
        Array.Empty<KeyValuePair<string, string>>();

    [JsonIgnore]
    public string? ValidationError { get; internal init; }
}
