using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record SubscriptionGroupSignupError
{
    /// <summary>
    /// Object that as key have subscription position in request subscriptions array and as value subscription errors object.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("subscriptions")]
    public IReadOnlyDictionary<string, SubscriptionGroupSubscriptionError>? Subscriptions
    {
        get;
        init => field = value?.ToOrdinalDictionary();
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payer_reference")]
    public string? PayerReference { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payer")]
    public PayerError? Payer { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("subscription_group")]
    public IReadOnlyList<string>? SubscriptionGroup { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payment_profile_id")]
    public string? PaymentProfileId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payer_id")]
    public string? PayerId { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(SubscriptionGroupSignupError? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Subscriptions.ValueEquals(other.Subscriptions)
            && PayerReference.ValueEquals(other.PayerReference)
            && Payer.ValueEquals(other.Payer)
            && SubscriptionGroup.ValueEquals(other.SubscriptionGroup)
            && PaymentProfileId.ValueEquals(other.PaymentProfileId)
            && PayerId.ValueEquals(other.PayerId)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Subscriptions);
        hash.AddValue(PayerReference);
        hash.AddValue(Payer);
        hash.AddValue(SubscriptionGroup);
        hash.AddValue(PaymentProfileId);
        hash.AddValue(PayerId);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
