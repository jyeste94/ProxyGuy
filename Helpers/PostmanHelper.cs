using System.Globalization;
using System.Text.Json;

namespace ProxyGuy.Helpers;

public static class PostmanHelper
{
    public static async Task WriteAsync(Stream destination, IEnumerable<RequestInfo> requests,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var writer = new Utf8JsonWriter(destination);
        writer.WriteStartObject();
        writer.WriteStartObject("info");
        writer.WriteString("_postman_id", Guid.NewGuid());
        writer.WriteString("name", "ProxyGuy Session " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        writer.WriteString("schema", "https://schema.getpostman.com/json/collection/v2.1.0/collection.json");
        writer.WriteEndObject();
        writer.WriteStartArray("item");
        var index = 0;
        foreach (var info in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            index++;
            string? body;
            try
            {
                RequestReplay.ValidateUrl(info.Url);
                body = await RequestReplay.LoadTextAsync(info, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException($"Request {index} of the export cannot be replayed. {ex.Message}", ex);
            }
            cancellationToken.ThrowIfCancellationRequested();

            writer.WriteStartObject();
            writer.WriteString("name", $"{info.Method} {info.Domain}");
            writer.WriteStartObject("request");
            writer.WriteString("method", info.Method);
            writer.WriteString("url", info.Url);
            writer.WriteStartArray("header");
            foreach (var header in info.RequestHeaders)
            {
                if (RequestReplay.ShouldSkipHeader(header.Key))
                    continue;
                writer.WriteStartObject();
                writer.WriteString("key", header.Key);
                writer.WriteString("value", header.Value);
                writer.WriteString("type", "text");
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            if (body != null)
            {
                writer.WriteStartObject("body");
                writer.WriteString("mode", "raw");
                writer.WriteString("raw", body);
                writer.WriteStartObject("options");
                writer.WriteStartObject("raw");
                writer.WriteString("language", GuessLanguage(info.RequestPayload.ContentType));
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
            writer.WriteStartArray("response");
            writer.WriteEndArray();
            writer.WriteEndObject();
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string GuessLanguage(string? contentType)
    {
        if (contentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
            return "json";
        if (contentType?.Contains("xml", StringComparison.OrdinalIgnoreCase) == true)
            return "xml";
        if (contentType?.Contains("html", StringComparison.OrdinalIgnoreCase) == true)
            return "html";
        return "text";
    }
}

