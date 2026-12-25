using System;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record CustomFieldValueChange
{
    [JsonPropertyName("event_type")]
    public required string EventType
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("metafield_name")]
    public required string MetafieldName
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("metafield_id")]
    public required int MetafieldId { get; init; }

    [JsonPropertyName("old_value")]
    public required string? OldValue { get; init; }

    [JsonPropertyName("new_value")]
    public required string? NewValue { get; init; }

    [JsonPropertyName("resource_type")]
    public required string ResourceType
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("resource_id")]
    public required int ResourceId { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];
}
