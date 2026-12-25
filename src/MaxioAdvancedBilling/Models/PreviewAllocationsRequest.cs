using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.Enums;

namespace MaxioAdvancedBilling.Models;

public record PreviewAllocationsRequest
{
    [JsonPropertyName("allocations")]
    public required IReadOnlyList<CreateAllocation> Allocations
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// To calculate proration amounts for a future time. Only within a current subscription period. Only ISO8601 format is supported.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("effective_proration_date")]
    public DateTimeOffset? EffectiveProrationDate { get; init; }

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

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(PreviewAllocationsRequest? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Allocations.ValueEquals(other.Allocations)
            && EffectiveProrationDate.ValueEquals(other.EffectiveProrationDate)
            && UpgradeCharge.ValueEquals(other.UpgradeCharge)
            && DowngradeCredit.ValueEquals(other.DowngradeCredit)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Allocations);
        hash.AddValue(EffectiveProrationDate);
        hash.AddValue(UpgradeCharge);
        hash.AddValue(DowngradeCredit);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
