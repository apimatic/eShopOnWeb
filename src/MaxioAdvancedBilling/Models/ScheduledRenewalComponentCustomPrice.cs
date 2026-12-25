using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Models.Enums;

namespace MaxioAdvancedBilling.Models;

/// <summary>
/// Custom pricing for a component within a scheduled renewal.
/// </summary>
public record ScheduledRenewalComponentCustomPrice
{
    /// <summary>
    /// Whether or not the price point includes tax
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("tax_included")]
    public bool? TaxIncluded { get; init; }

    /// <summary>
    /// Omit for On/Off components.
    /// </summary>
    [JsonPropertyName("pricing_scheme")]
    public required PricingScheme PricingScheme
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// On/off components only need one price bracket starting at 1.
    /// </summary>
    [JsonPropertyName("prices")]
    public required IReadOnlyList<Price> Prices
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    public virtual bool Equals(ScheduledRenewalComponentCustomPrice? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return TaxIncluded.ValueEquals(other.TaxIncluded)
            && PricingScheme.ValueEquals(other.PricingScheme)
            && Prices.ValueEquals(other.Prices);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(TaxIncluded);
        hash.AddValue(PricingScheme);
        hash.AddValue(Prices);

        return hash.ToHashCode();
    }
}
