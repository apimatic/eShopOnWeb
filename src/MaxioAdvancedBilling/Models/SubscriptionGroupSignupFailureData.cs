using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record SubscriptionGroupSignupFailureData
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payer_id")]
    public int? PayerId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payer_reference")]
    public string? PayerReference { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payment_profile_id")]
    public int? PaymentProfileId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payment_collection_method")]
    public string? PaymentCollectionMethod { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payer_attributes")]
    public PayerAttributes? PayerAttributes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("credit_card_attributes")]
    public SubscriptionGroupCreditCard? CreditCardAttributes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("bank_account_attributes")]
    public SubscriptionGroupBankAccount? BankAccountAttributes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("subscriptions")]
    public IReadOnlyList<SubscriptionGroupSignupItem>? Subscriptions { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(SubscriptionGroupSignupFailureData? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return PayerId.ValueEquals(other.PayerId)
            && PayerReference.ValueEquals(other.PayerReference)
            && PaymentProfileId.ValueEquals(other.PaymentProfileId)
            && PaymentCollectionMethod.ValueEquals(other.PaymentCollectionMethod)
            && PayerAttributes.ValueEquals(other.PayerAttributes)
            && CreditCardAttributes.ValueEquals(other.CreditCardAttributes)
            && BankAccountAttributes.ValueEquals(other.BankAccountAttributes)
            && Subscriptions.ValueEquals(other.Subscriptions)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(PayerId);
        hash.AddValue(PayerReference);
        hash.AddValue(PaymentProfileId);
        hash.AddValue(PaymentCollectionMethod);
        hash.AddValue(PayerAttributes);
        hash.AddValue(CreditCardAttributes);
        hash.AddValue(BankAccountAttributes);
        hash.AddValue(Subscriptions);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
