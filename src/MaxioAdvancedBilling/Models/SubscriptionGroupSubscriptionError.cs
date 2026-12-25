using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

/// <summary>
/// Object which contains subscription errors.
/// </summary>
public record SubscriptionGroupSubscriptionError
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product")]
    public IReadOnlyList<string>? Product { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_price_point_id")]
    public IReadOnlyList<string>? ProductPricePointId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payment_profile")]
    public IReadOnlyList<string>? PaymentProfile { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payment_profile.chargify_token")]
    public IReadOnlyList<string>? PaymentProfileChargifyToken { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("base")]
    public IReadOnlyList<string>? Base { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payment_profile.expiration_month")]
    public IReadOnlyList<string>? PaymentProfileExpirationMonth { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payment_profile.expiration_year")]
    public IReadOnlyList<string>? PaymentProfileExpirationYear { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payment_profile.full_number")]
    public IReadOnlyList<string>? PaymentProfileFullNumber { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(SubscriptionGroupSubscriptionError? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Product.ValueEquals(other.Product)
            && ProductPricePointId.ValueEquals(other.ProductPricePointId)
            && PaymentProfile.ValueEquals(other.PaymentProfile)
            && PaymentProfileChargifyToken.ValueEquals(other.PaymentProfileChargifyToken)
            && Base.ValueEquals(other.Base)
            && PaymentProfileExpirationMonth.ValueEquals(other.PaymentProfileExpirationMonth)
            && PaymentProfileExpirationYear.ValueEquals(other.PaymentProfileExpirationYear)
            && PaymentProfileFullNumber.ValueEquals(other.PaymentProfileFullNumber)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Product);
        hash.AddValue(ProductPricePointId);
        hash.AddValue(PaymentProfile);
        hash.AddValue(PaymentProfileChargifyToken);
        hash.AddValue(Base);
        hash.AddValue(PaymentProfileExpirationMonth);
        hash.AddValue(PaymentProfileExpirationYear);
        hash.AddValue(PaymentProfileFullNumber);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
