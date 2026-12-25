using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record MovementLineItem
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_id")]
    public int? ProductId { get; init; }

    /// <summary>
    /// For Product (or "baseline") line items, this field will have a value of <c>0</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("component_id")]
    public int? ComponentId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("price_point_id")]
    public int? PricePointId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("mrr")]
    public int? Mrr { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("mrr_movements")]
    public IReadOnlyList<MrrMovement>? MrrMovements { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("quantity")]
    public int? Quantity { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("prev_quantity")]
    public int? PrevQuantity { get; init; }

    /// <summary>
    /// When <c>true</c>, the line item's MRR value will contribute to the <c>plan</c> breakout. When <c>false</c>, the line item contributes to the <c>usage</c> breakout.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("recurring")]
    public bool? Recurring { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(MovementLineItem? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return ProductId.ValueEquals(other.ProductId)
            && ComponentId.ValueEquals(other.ComponentId)
            && PricePointId.ValueEquals(other.PricePointId)
            && Name.ValueEquals(other.Name)
            && Mrr.ValueEquals(other.Mrr)
            && MrrMovements.ValueEquals(other.MrrMovements)
            && Quantity.ValueEquals(other.Quantity)
            && PrevQuantity.ValueEquals(other.PrevQuantity)
            && Recurring.ValueEquals(other.Recurring)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(ProductId);
        hash.AddValue(ComponentId);
        hash.AddValue(PricePointId);
        hash.AddValue(Name);
        hash.AddValue(Mrr);
        hash.AddValue(MrrMovements);
        hash.AddValue(Quantity);
        hash.AddValue(PrevQuantity);
        hash.AddValue(Recurring);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
