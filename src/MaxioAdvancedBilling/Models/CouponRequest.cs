using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record CouponRequest
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("coupon")]
    public CouponPayload? Coupon { get; init; }

    /// <summary>
    /// An object where the keys are product IDs or handles (prefixed with 'handle:'), and the values are booleans indicating if the coupon should be applicable to the product.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("restricted_products")]
    public IReadOnlyDictionary<string, bool>? RestrictedProducts
    {
        get;
        init => field = value?.ToOrdinalDictionary();
    }

    /// <summary>
    /// An object where the keys are component IDs or handles (prefixed with 'handle:'), and the values are booleans indicating if the coupon should be applicable to the component.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("restricted_components")]
    public IReadOnlyDictionary<string, bool>? RestrictedComponents
    {
        get;
        init => field = value?.ToOrdinalDictionary();
    }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(CouponRequest? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Coupon.ValueEquals(other.Coupon)
            && RestrictedProducts.ValueEquals(other.RestrictedProducts)
            && RestrictedComponents.ValueEquals(other.RestrictedComponents)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Coupon);
        hash.AddValue(RestrictedProducts);
        hash.AddValue(RestrictedComponents);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
