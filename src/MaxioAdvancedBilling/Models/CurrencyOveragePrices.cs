using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.Enums;

namespace MaxioAdvancedBilling.Models;

/// <summary>
/// Extends a component price point with currency overage prices.
/// </summary>
public record CurrencyOveragePrices
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("id")]
    public int? Id { get; init; }

    /// <summary>
    /// Price point type. We expose the following types:
    /// 1. <b>default</b>: a price point that is marked as a default price for a certain product.
    /// 2. <b>custom</b>: a custom price point.
    /// 3. <b>catalog</b>: a price point that is <b>not</b> marked as a default price for a certain product and is <b>not</b> a custom one.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("type")]
    public PricePointType? Type { get; init; }

    /// <summary>
    /// Note: Refer to type attribute instead.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("default")]
    public bool? Default { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>
    /// The identifier for the pricing scheme. See <see href="https://help.chargify.com/products/product-components.html">Product Components</see> for an overview of pricing schemes.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("pricing_scheme")]
    public PricingScheme? PricingScheme { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("component_id")]
    public int? ComponentId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("handle")]
    public string? Handle { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("prices")]
    public IReadOnlyList<ComponentPrice>? Prices { get; init; }

    /// <summary>
    /// Whether to use the site level exchange rate or define your own prices for each currency if you have multiple currencies defined on the site. Defaults to true during creation.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("use_site_exchange_rate")]
    public bool? UseSiteExchangeRate { get; init; }

    /// <summary>
    /// (only used for Custom Pricing - ie. when the price point's type is <c>custom</c>) The id of the subscription that the custom price point is for.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("subscription_id")]
    public int? SubscriptionId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("tax_included")]
    public bool? TaxIncluded { get; init; }

    /// <summary>
    /// The numerical interval. e.g., an interval of ‘30’ coupled with an interval_unit of day would mean this component price point would renew every 30 days. This property is only available for sites with Multifrequency enabled.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("interval")]
    public int? Interval { get; init; }

    /// <summary>
    /// A string representing the interval unit for this component price point, either month or day. This property is only available for sites with Multifrequency enabled.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("interval_unit")]
    public IntervalUnit? IntervalUnit { get; init; }

    /// <summary>
    /// An array of currency pricing data is available when multiple currencies are defined for the site. It varies based on the use_site_exchange_rate setting for the price point. This parameter is present only in the response of read endpoints, after including the appropriate query parameter. The clone endpoint always returns currency prices if they are present.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("currency_prices")]
    public IReadOnlyList<ComponentCurrencyPrice>? CurrencyPrices { get; init; }

    /// <summary>
    /// Applicable only to prepaid usage components. An array of overage price brackets.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("overage_prices")]
    public IReadOnlyList<ComponentPrice>? OveragePrices { get; init; }

    /// <summary>
    /// Applicable only to prepaid usage components. Pricing scheme for overage pricing.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("overage_pricing_scheme")]
    public PricingScheme? OveragePricingScheme { get; init; }

    /// <summary>
    /// Applicable only to prepaid usage components. Boolean which controls whether or not the allocated quantity should be renewed at the beginning of each period.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("renew_prepaid_allocation")]
    public bool? RenewPrepaidAllocation { get; init; }

    /// <summary>
    /// Applicable only to prepaid usage components. Boolean which controls whether or not remaining units should be rolled over to the next period.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("rollover_prepaid_remainder")]
    public bool? RolloverPrepaidRemainder { get; init; }

    /// <summary>
    /// Applicable only to prepaid usage components where rollover_prepaid_remainder is true. The number of <c>expiration_interval_unit</c>s after which rollover amounts should expire.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("expiration_interval")]
    public int? ExpirationInterval { get; init; }

    /// <summary>
    /// Applicable only to prepaid usage components where rollover_prepaid_remainder is true. A string representing the expiration interval unit for this component, either month or day.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("expiration_interval_unit")]
    public ExpirationIntervalUnit? ExpirationIntervalUnit { get; init; }

    /// <summary>
    /// Applicable only to prepaid usage components. An array of currency pricing data for overage prices.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("currency_overage_prices")]
    public IReadOnlyList<ComponentCurrencyPrice>? CurrencyOveragePricesValue { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(CurrencyOveragePrices? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Id.ValueEquals(other.Id)
            && Type.ValueEquals(other.Type)
            && Default.ValueEquals(other.Default)
            && Name.ValueEquals(other.Name)
            && PricingScheme.ValueEquals(other.PricingScheme)
            && ComponentId.ValueEquals(other.ComponentId)
            && Handle.ValueEquals(other.Handle)
            && ArchivedAt.ValueEquals(other.ArchivedAt)
            && CreatedAt.ValueEquals(other.CreatedAt)
            && UpdatedAt.ValueEquals(other.UpdatedAt)
            && Prices.ValueEquals(other.Prices)
            && UseSiteExchangeRate.ValueEquals(other.UseSiteExchangeRate)
            && SubscriptionId.ValueEquals(other.SubscriptionId)
            && TaxIncluded.ValueEquals(other.TaxIncluded)
            && Interval.ValueEquals(other.Interval)
            && IntervalUnit.ValueEquals(other.IntervalUnit)
            && CurrencyPrices.ValueEquals(other.CurrencyPrices)
            && OveragePrices.ValueEquals(other.OveragePrices)
            && OveragePricingScheme.ValueEquals(other.OveragePricingScheme)
            && RenewPrepaidAllocation.ValueEquals(other.RenewPrepaidAllocation)
            && RolloverPrepaidRemainder.ValueEquals(other.RolloverPrepaidRemainder)
            && ExpirationInterval.ValueEquals(other.ExpirationInterval)
            && ExpirationIntervalUnit.ValueEquals(other.ExpirationIntervalUnit)
            && CurrencyOveragePricesValue.ValueEquals(other.CurrencyOveragePricesValue)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Id);
        hash.AddValue(Type);
        hash.AddValue(Default);
        hash.AddValue(Name);
        hash.AddValue(PricingScheme);
        hash.AddValue(ComponentId);
        hash.AddValue(Handle);
        hash.AddValue(ArchivedAt);
        hash.AddValue(CreatedAt);
        hash.AddValue(UpdatedAt);
        hash.AddValue(Prices);
        hash.AddValue(UseSiteExchangeRate);
        hash.AddValue(SubscriptionId);
        hash.AddValue(TaxIncluded);
        hash.AddValue(Interval);
        hash.AddValue(IntervalUnit);
        hash.AddValue(CurrencyPrices);
        hash.AddValue(OveragePrices);
        hash.AddValue(OveragePricingScheme);
        hash.AddValue(RenewPrepaidAllocation);
        hash.AddValue(RolloverPrepaidRemainder);
        hash.AddValue(ExpirationInterval);
        hash.AddValue(ExpirationIntervalUnit);
        hash.AddValue(CurrencyOveragePricesValue);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
