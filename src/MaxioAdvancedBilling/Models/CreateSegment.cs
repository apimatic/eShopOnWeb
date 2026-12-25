using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;

namespace MaxioAdvancedBilling.Models;

public record CreateSegment
{
    /// <summary>
    /// A value that will occur in your events that you want to bill upon. The type of the value depends on the property type in the related event based billing metric.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("segment_property_1_value")]
    public SegmentProperty1Value? SegmentProperty1Value { get; init; }

    /// <summary>
    /// A value that will occur in your events that you want to bill upon. The type of the value depends on the property type in the related event based billing metric.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("segment_property_2_value")]
    public SegmentProperty2Value? SegmentProperty2Value { get; init; }

    /// <summary>
    /// A value that will occur in your events that you want to bill upon. The type of the value depends on the property type in the related event based billing metric.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("segment_property_3_value")]
    public SegmentProperty3Value? SegmentProperty3Value { get; init; }

    /// <summary>
    /// A value that will occur in your events that you want to bill upon. The type of the value depends on the property type in the related event based billing metric.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("segment_property_4_value")]
    public SegmentProperty4Value? SegmentProperty4Value { get; init; }

    /// <summary>
    /// The identifier for the pricing scheme. See <see href="https://help.chargify.com/products/product-components.html">Product Components</see> for an overview of pricing schemes.
    /// </summary>
    [JsonPropertyName("pricing_scheme")]
    public required PricingScheme PricingScheme
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("prices")]
    public IReadOnlyList<CreateOrUpdateSegmentPrice>? Prices { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(CreateSegment? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return SegmentProperty1Value.ValueEquals(other.SegmentProperty1Value)
            && SegmentProperty2Value.ValueEquals(other.SegmentProperty2Value)
            && SegmentProperty3Value.ValueEquals(other.SegmentProperty3Value)
            && SegmentProperty4Value.ValueEquals(other.SegmentProperty4Value)
            && PricingScheme.ValueEquals(other.PricingScheme)
            && Prices.ValueEquals(other.Prices)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(SegmentProperty1Value);
        hash.AddValue(SegmentProperty2Value);
        hash.AddValue(SegmentProperty3Value);
        hash.AddValue(SegmentProperty4Value);
        hash.AddValue(PricingScheme);
        hash.AddValue(Prices);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
