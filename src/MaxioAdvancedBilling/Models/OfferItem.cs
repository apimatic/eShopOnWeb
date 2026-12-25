using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.Enums;

namespace MaxioAdvancedBilling.Models;

public record OfferItem
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("component_id")]
    public int? ComponentId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("price_point_id")]
    public int? PricePointId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("starting_quantity")]
    public string? StartingQuantity { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("editable")]
    public bool? Editable { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("component_unit_price")]
    public string? ComponentUnitPrice { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("component_name")]
    public string? ComponentName { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("price_point_name")]
    public string? PricePointName { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("currency_prices")]
    public IReadOnlyList<CurrencyPrice>? CurrencyPrices { get; init; }

    /// <summary>
    /// The numerical interval. e.g., an interval of '30' coupled with an interval_unit of day would mean this component price point would renew every 30 days. This property is only available for sites with Multifrequency enabled.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("interval")]
    public int? Interval { get; init; }

    /// <summary>
    /// A string representing the interval unit for this component price point, either month or day. This property is only available for sites with Multifrequency enabled.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("interval_unit")]
    public IntervalUnit? IntervalUnit { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(OfferItem? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return ComponentId.ValueEquals(other.ComponentId)
            && PricePointId.ValueEquals(other.PricePointId)
            && StartingQuantity.ValueEquals(other.StartingQuantity)
            && Editable.ValueEquals(other.Editable)
            && ComponentUnitPrice.ValueEquals(other.ComponentUnitPrice)
            && ComponentName.ValueEquals(other.ComponentName)
            && PricePointName.ValueEquals(other.PricePointName)
            && CurrencyPrices.ValueEquals(other.CurrencyPrices)
            && Interval.ValueEquals(other.Interval)
            && IntervalUnit.ValueEquals(other.IntervalUnit)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(ComponentId);
        hash.AddValue(PricePointId);
        hash.AddValue(StartingQuantity);
        hash.AddValue(Editable);
        hash.AddValue(ComponentUnitPrice);
        hash.AddValue(ComponentName);
        hash.AddValue(PricePointName);
        hash.AddValue(CurrencyPrices);
        hash.AddValue(Interval);
        hash.AddValue(IntervalUnit);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
