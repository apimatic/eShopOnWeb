using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.AnyOf;

namespace MaxioAdvancedBilling.Models;

public record PrepaidUsage
{
    [JsonPropertyName("previous_unit_balance")]
    [MinLength(1)]
    public required string PreviousUnitBalance
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("previous_overage_unit_balance")]
    [MinLength(1)]
    public required string PreviousOverageUnitBalance
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("new_unit_balance")]
    public required NewUnitBalance NewUnitBalance
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("new_overage_unit_balance")]
    public required NewOverageUnitBalance NewOverageUnitBalance
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("usage_quantity")]
    public required int UsageQuantity { get; init; }

    [JsonPropertyName("overage_usage_quantity")]
    public required int OverageUsageQuantity { get; init; }

    [JsonPropertyName("component_id")]
    public required int ComponentId { get; init; }

    [JsonPropertyName("component_handle")]
    public required string ComponentHandle
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("memo")]
    public required string Memo
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("allocation_details")]
    public required IReadOnlyList<PrepaidUsageAllocationDetail> AllocationDetails
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(PrepaidUsage? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return PreviousUnitBalance.ValueEquals(other.PreviousUnitBalance)
            && PreviousOverageUnitBalance.ValueEquals(other.PreviousOverageUnitBalance)
            && NewUnitBalance.ValueEquals(other.NewUnitBalance)
            && NewOverageUnitBalance.ValueEquals(other.NewOverageUnitBalance)
            && UsageQuantity.ValueEquals(other.UsageQuantity)
            && OverageUsageQuantity.ValueEquals(other.OverageUsageQuantity)
            && ComponentId.ValueEquals(other.ComponentId)
            && ComponentHandle.ValueEquals(other.ComponentHandle)
            && Memo.ValueEquals(other.Memo)
            && AllocationDetails.ValueEquals(other.AllocationDetails)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(PreviousUnitBalance);
        hash.AddValue(PreviousOverageUnitBalance);
        hash.AddValue(NewUnitBalance);
        hash.AddValue(NewOverageUnitBalance);
        hash.AddValue(UsageQuantity);
        hash.AddValue(OverageUsageQuantity);
        hash.AddValue(ComponentId);
        hash.AddValue(ComponentHandle);
        hash.AddValue(Memo);
        hash.AddValue(AllocationDetails);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
