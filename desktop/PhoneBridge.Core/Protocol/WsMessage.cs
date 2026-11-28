using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhoneBridge.Core.Protocol;

/// <summary>
/// Unified WebSocket message frame (docs/05-protocol.md §4.1):
/// { "t": "&lt;type&gt;", "from": "&lt;deviceId&gt;", "to": "&lt;deviceId|null&gt;", "sid": "&lt;sessionId&gt;", "d": { … } }
/// </summary>
public sealed record WsMessage
{
    [JsonPropertyName("t")]
    public required string Type { get; init; }

    [JsonPropertyName("from")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? From { get; init; }

    [JsonPropertyName("to")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? To { get; init; }

    [JsonPropertyName("sid")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sid { get; init; }

    [JsonPropertyName("d")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Data { get; init; }

    /// <summary>Serialize with nulls omitted except where the protocol requires "to": null (broadcast).</summary>
    public string ToJson(bool includeNullTo = false)
    {
        if (includeNullTo && To is null)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteString("t", Type);
                if (From is not null) writer.WriteString("from", From);
                writer.WriteNull("to");
                if (Sid is not null) writer.WriteString("sid", Sid);
                if (Data is not null)
                {
                    writer.WritePropertyName("d");
                    Data.Value.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            return System.Text.Encoding.UTF8.GetString(stream.ToArray());
        }
        return JsonSerializer.Serialize(this, ApiJson.Options);
    }

    public static WsMessage? Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<WsMessage>(json, ApiJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static WsMessage Create(string type, object? data = null, string? sid = null, string? to = null, string? from = null)
    {
        JsonElement? element = data is null
            ? null
            : JsonSerializer.SerializeToElement(data, data.GetType(), ApiJson.Options);
        return new WsMessage { Type = type, Data = element, Sid = sid, To = to, From = from };
    }

    public T? GetData<T>()
    {
        if (Data is null) return default;
        return Data.Value.Deserialize<T>(ApiJson.Options);
    }
}
