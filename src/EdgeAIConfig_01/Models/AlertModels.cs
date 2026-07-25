using System.Text.Json.Serialization;

namespace EdgeAIConfig_01.Models;

public sealed record AlertLog(
    [property: JsonPropertyName("id")]
    string Id,
    [property: JsonPropertyName("timestamp")]
    DateTime Timestamp,
    [property: JsonPropertyName("event_type")]
    string EventType,
    [property: JsonPropertyName("status")]
    string Status,
    [property: JsonPropertyName("description")]
    string Description,
    [property: JsonPropertyName("snapshot_url")]
    string SnapshotUrl,
    [property: JsonPropertyName("fps")]
    double Fps);
