using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.Enums;

namespace MaxioAdvancedBilling.Models;

public record CreatePrepaidUsageComponentPricePoint
{
    [JsonPropertyName("name")]
    public required string Name
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("handle")]
    public string? Handle { get; init; }

    /// <summary>
    /// The identifier for the pricing scheme. See <see href="https://help.chargify.com/products/product-components.html">Product Components</see> for an overview of pricing schemes.
    /// </summary>
    [JsonPropertyName("pricing_scheme")]
    public required PricingScheme PricingScheme
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("prices")]
    public required IReadOnlyList<Price> Prices
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("overage_pricing")]
    public required OveragePricing OveragePricing
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// Whether to use the site level exchange rate or define your own prices for each currency if you have multiple currencies defined on the site.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("use_site_exchange_rate")]
    public bool? UseSiteExchangeRate { get; init; } = true;

    /// <summary>
    /// (only for prepaid usage components) Boolean which controls whether or not remaining units should be rolled over to the next period.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("rollover_prepaid_remainder")]
    public bool? RolloverPrepaidRemainder { get; init; }

    /// <summary>
    /// (only for prepaid usage components) Boolean which controls whether or not the allocated quantity should be renewed at the beginning of each period.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("renew_prepaid_allocation")]
    public bool? RenewPrepaidAllocation { get; init; }

    /// <summary>
    /// (only for prepaid usage components where rollover_prepaid_remainder is true) The number of <c>expiration_interval_unit</c>s after which rollover amounts should expire.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("expiration_interval")]
    public double? ExpirationInterval { get; init; }

    /// <summary>
    /// (only for prepaid usage components where rollover_prepaid_remainder is true) A string representing the expiration interval unit for this component, either month or day.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("expiration_interval_unit")]
    public ExpirationIntervalUnit? ExpirationIntervalUnit { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(CreatePrepaidUsageComponentPricePoint? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Name.ValueEquals(other.Name)
            && Handle.ValueEquals(other.Handle)
            && PricingScheme.ValueEquals(other.PricingScheme)
            && Prices.ValueEquals(other.Prices)
            && OveragePricing.ValueEquals(other.OveragePricing)
            && UseSiteExchangeRate.ValueEquals(other.UseSiteExchangeRate)
            && RolloverPrepaidRemainder.ValueEquals(other.RolloverPrepaidRemainder)
            && RenewPrepaidAllocation.ValueEquals(other.RenewPrepaidAllocation)
            && ExpirationInterval.ValueEquals(other.ExpirationInterval)
            && ExpirationIntervalUnit.ValueEquals(other.ExpirationIntervalUnit)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Name);
        hash.AddValue(Handle);
        hash.AddValue(PricingScheme);
        hash.AddValue(Prices);
        hash.AddValue(OveragePricing);
        hash.AddValue(UseSiteExchangeRate);
        hash.AddValue(RolloverPrepaidRemainder);
        hash.AddValue(RenewPrepaidAllocation);
        hash.AddValue(ExpirationInterval);
        hash.AddValue(ExpirationIntervalUnit);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
