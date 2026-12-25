using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record ScheduledRenewalItemRequestBodyComponent
{
    /// <summary>
    /// Item type to add. Either Product or Component.
    /// </summary>
    [JsonInclude]
    [JsonPropertyName("item_type")]
    public string ItemType { get; private init; } = "Component";

    /// <summary>
    /// Product or component identifier.
    /// </summary>
    [JsonPropertyName("item_id")]
    public required int ItemId { get; init; }

    /// <summary>
    /// Price point identifier.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("price_point_id")]
    public int? PricePointId { get; init; }

    /// <summary>
    /// (Optional) Quantity for the item.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("quantity")]
    public int? Quantity { get; init; }

    /// <summary>
    /// Custom pricing for a component within a scheduled renewal.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("custom_price")]
    public ScheduledRenewalComponentCustomPrice? CustomPrice { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];
}
