using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record ListProductsFilter
{
    /// <summary>
    /// Allows fetching products with matching id based on provided values. Use in query <c>filter[ids]=1,2,3</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("ids")]
    [MinLength(1)]
    public IReadOnlyList<int>? Ids { get; init; }

    /// <summary>
    /// Allows fetching products only if a prepaid product price point is present or not. To use this filter you also have to include the following param in the request <c>include=prepaid_product_price_point</c>. Use in query <c>filter[prepaid_product_price_point][product_price_point_id]=not_null</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("prepaid_product_price_point")]
    public PrepaidProductPricePointFilter? PrepaidProductPricePoint { get; init; }

    /// <summary>
    /// Allows fetching products with matching use_site_exchange_rate based on provided value (refers to default price point). Use in query <c>filter[use_site_exchange_rate]=true</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("use_site_exchange_rate")]
    public bool? UseSiteExchangeRate { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(ListProductsFilter? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Ids.ValueEquals(other.Ids)
            && PrepaidProductPricePoint.ValueEquals(other.PrepaidProductPricePoint)
            && UseSiteExchangeRate.ValueEquals(other.UseSiteExchangeRate)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Ids);
        hash.AddValue(PrepaidProductPricePoint);
        hash.AddValue(UseSiteExchangeRate);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
