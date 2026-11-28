using System.Text.Json;
using System.Text.Json.Serialization;

namespace SignalServer.Signaling;

/// <summary>
/// Unified WS message envelope (docs/05 §4.1):
/// { "t": type, "from": deviceId|null, "to": deviceId|null, "sid": sessionId, "d": payload }.
/// </summary>
public sealed class WsEnvelope
{
    [JsonPropertyName("t")]
    public string? Type { get; set; }

    [JsonPropertyName("from")]
    public string? From { get; set; }

    [JsonPropertyName("to")]
    public string? To { get; set; }

    [JsonPropertyName("sid")]
    public string? Sid { get; set; }

    [JsonPropertyName("d")]
    public JsonElement? Data { get; set; }

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string Serialize() => JsonSerializer.Serialize(this, JsonOptions);

    public static WsEnvelope? Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<WsEnvelope>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static WsEnvelope Server(string type, string? to, string? sid, object? data) => new()
    {
        Type = type,
        From = null,
        To = to,
        Sid = sid,
        Data = data is null
            ? null
            : JsonSerializer.SerializeToElement(data, data.GetType(), JsonOptions),
    };

    public static WsEnvelope Error(string code, string message) => new()
    {
        Type = "error",
        From = null,
        Data = JsonSerializer.SerializeToElement(
            new { code, message }, JsonOptions),
    };

    /// <summary>Reads a string field from the payload (d).</summary>
    public string? GetString(string property)
    {
        if (Data is null || Data.Value.ValueKind != JsonValueKind.Object) return null;
        if (!Data.Value.TryGetProperty(property, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    /// <summary>Reads a numeric field from the payload (d).</summary>
    public long? GetInt64(string property)
    {
        if (Data is null || Data.Value.ValueKind != JsonValueKind.Object) return null;
        if (!Data.Value.TryGetProperty(property, out var value)) return null;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long n) ? n : null;
    }
}
