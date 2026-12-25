using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.Enums;

namespace MaxioAdvancedBilling.Models;

public record AllocationPreview
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("start_date")]
    public DateTimeOffset? StartDate { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("end_date")]
    public DateTimeOffset? EndDate { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("subtotal_in_cents")]
    public long? SubtotalInCents { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("total_tax_in_cents")]
    public long? TotalTaxInCents { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("total_discount_in_cents")]
    public long? TotalDiscountInCents { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("total_in_cents")]
    public long? TotalInCents { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("direction")]
    public AllocationPreviewDirection? Direction { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("proration_scheme")]
    public string? ProrationScheme { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("line_items")]
    public IReadOnlyList<AllocationPreviewLineItem>? LineItems { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("accrue_charge")]
    public bool? AccrueCharge { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("allocations")]
    public IReadOnlyList<AllocationPreviewItem>? Allocations { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("period_type")]
    public string? PeriodType { get; init; }

    /// <summary>
    /// An integer representing the amount of the subscription's current balance
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("existing_balance_in_cents")]
    public long? ExistingBalanceInCents { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(AllocationPreview? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return StartDate.ValueEquals(other.StartDate)
            && EndDate.ValueEquals(other.EndDate)
            && SubtotalInCents.ValueEquals(other.SubtotalInCents)
            && TotalTaxInCents.ValueEquals(other.TotalTaxInCents)
            && TotalDiscountInCents.ValueEquals(other.TotalDiscountInCents)
            && TotalInCents.ValueEquals(other.TotalInCents)
            && Direction.ValueEquals(other.Direction)
            && ProrationScheme.ValueEquals(other.ProrationScheme)
            && LineItems.ValueEquals(other.LineItems)
            && AccrueCharge.ValueEquals(other.AccrueCharge)
            && Allocations.ValueEquals(other.Allocations)
            && PeriodType.ValueEquals(other.PeriodType)
            && ExistingBalanceInCents.ValueEquals(other.ExistingBalanceInCents)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(StartDate);
        hash.AddValue(EndDate);
        hash.AddValue(SubtotalInCents);
        hash.AddValue(TotalTaxInCents);
        hash.AddValue(TotalDiscountInCents);
        hash.AddValue(TotalInCents);
        hash.AddValue(Direction);
        hash.AddValue(ProrationScheme);
        hash.AddValue(LineItems);
        hash.AddValue(AccrueCharge);
        hash.AddValue(Allocations);
        hash.AddValue(PeriodType);
        hash.AddValue(ExistingBalanceInCents);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
