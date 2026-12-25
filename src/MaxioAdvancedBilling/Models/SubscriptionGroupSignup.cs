using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.Enums;

namespace MaxioAdvancedBilling.Models;

public record SubscriptionGroupSignup
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payment_profile_id")]
    public int? PaymentProfileId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payer_id")]
    public int? PayerId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payer_reference")]
    public string? PayerReference { get; init; }

    /// <summary>
    /// The type of payment collection to be used in the subscription. For legacy Statements Architecture valid options are - <c>invoice</c>, <c>automatic</c>. For current Relationship Invoicing Architecture valid options are - <c>remittance</c>, <c>automatic</c>, <c>prepaid</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payment_collection_method")]
    public CollectionMethod? PaymentCollectionMethod { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payer_attributes")]
    public PayerAttributes? PayerAttributes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("credit_card_attributes")]
    public SubscriptionGroupCreditCard? CreditCardAttributes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("bank_account_attributes")]
    public SubscriptionGroupBankAccount? BankAccountAttributes { get; init; }

    [JsonPropertyName("subscriptions")]
    public required IReadOnlyList<SubscriptionGroupSignupItem> Subscriptions
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(SubscriptionGroupSignup? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return PaymentProfileId.ValueEquals(other.PaymentProfileId)
            && PayerId.ValueEquals(other.PayerId)
            && PayerReference.ValueEquals(other.PayerReference)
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
        hash.AddValue(PaymentProfileId);
        hash.AddValue(PayerId);
        hash.AddValue(PayerReference);
        hash.AddValue(PaymentCollectionMethod);
        hash.AddValue(PayerAttributes);
        hash.AddValue(CreditCardAttributes);
        hash.AddValue(BankAccountAttributes);
        hash.AddValue(Subscriptions);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
