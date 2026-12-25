using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.Enums;

namespace MaxioAdvancedBilling.Models;

/// <summary>
/// Used in place of <c>price_point_id</c> to define a custom price point unique to the subscription. You still need to provide <c>component_id</c>.
/// </summary>
public record SubscriptionGroupComponentCustomPrice
{
    /// <summary>
    /// The identifier for the pricing scheme. See <see href="https://help.chargify.com/products/product-components.html">Product Components</see> for an overview of pricing schemes.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("pricing_scheme")]
    public PricingScheme? PricingScheme { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("prices")]
    public IReadOnlyList<Price>? Prices { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("overage_pricing")]
    public IReadOnlyList<ComponentCustomPrice>? OveragePricing { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(SubscriptionGroupComponentCustomPrice? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return PricingScheme.ValueEquals(other.PricingScheme)
            && Prices.ValueEquals(other.Prices)
            && OveragePricing.ValueEquals(other.OveragePricing)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(PricingScheme);
        hash.AddValue(Prices);
        hash.AddValue(OveragePricing);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
