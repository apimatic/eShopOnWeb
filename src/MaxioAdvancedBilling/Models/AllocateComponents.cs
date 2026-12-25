using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.Enums;

namespace MaxioAdvancedBilling.Models;

public record AllocateComponents
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("proration_upgrade_scheme")]
    public string? ProrationUpgradeScheme { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("proration_downgrade_scheme")]
    public string? ProrationDowngradeScheme { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("allocations")]
    public IReadOnlyList<CreateAllocation>? Allocations { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("accrue_charge")]
    public bool? AccrueCharge { get; init; }

    /// <summary>
    /// The type of credit to be created when upgrading/downgrading. Defaults to the component and then site setting if one is not provided.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("upgrade_charge")]
    public CreditType? UpgradeCharge { get; init; }

    /// <summary>
    /// The type of credit to be created when upgrading/downgrading. Defaults to the component and then site setting if one is not provided.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("downgrade_credit")]
    public CreditType? DowngradeCredit { get; init; }

    /// <summary>
    /// (Optional) If not passed, the allocation(s) will use the payment collection method on the subscription.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payment_collection_method")]
    public CollectionMethod? PaymentCollectionMethod { get; init; }

    /// <summary>
    /// If true, if the immediate component payment fails, initiate dunning for the subscription.
    /// Otherwise, leave the charges on the subscription to pay for at renewal.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("initiate_dunning")]
    public bool? InitiateDunning { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(AllocateComponents? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return ProrationUpgradeScheme.ValueEquals(other.ProrationUpgradeScheme)
            && ProrationDowngradeScheme.ValueEquals(other.ProrationDowngradeScheme)
            && Allocations.ValueEquals(other.Allocations)
            && AccrueCharge.ValueEquals(other.AccrueCharge)
            && UpgradeCharge.ValueEquals(other.UpgradeCharge)
            && DowngradeCredit.ValueEquals(other.DowngradeCredit)
            && PaymentCollectionMethod.ValueEquals(other.PaymentCollectionMethod)
            && InitiateDunning.ValueEquals(other.InitiateDunning)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(ProrationUpgradeScheme);
        hash.AddValue(ProrationDowngradeScheme);
        hash.AddValue(Allocations);
        hash.AddValue(AccrueCharge);
        hash.AddValue(UpgradeCharge);
        hash.AddValue(DowngradeCredit);
        hash.AddValue(PaymentCollectionMethod);
        hash.AddValue(InitiateDunning);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
