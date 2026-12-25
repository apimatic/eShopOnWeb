using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;

namespace MaxioAdvancedBilling.Models;

public record SubscriptionComponent
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("id")]
    public int? Id { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>
    /// A handle for the component type
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("kind")]
    public ComponentKind? Kind { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("unit_name")]
    public string? UnitName { get; init; }

    /// <summary>
    /// (for on/off components) indicates if the component is enabled for the subscription.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("enabled")]
    public bool? Enabled { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("unit_balance")]
    public UnitBalanceSubscriptionComponent? UnitBalance { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("currency")]
    public string? Currency { get; init; }

    /// <summary>
    /// For Quantity-based components: The current allocation for the component on the given subscription. For On/Off components: Use 1 for on. Use 0 for off.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("allocated_quantity")]
    public AllocatedQuantitySubscriptionComponent? AllocatedQuantity { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("pricing_scheme")]
    public PricingScheme? PricingScheme { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("component_id")]
    public int? ComponentId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("component_handle")]
    public string? ComponentHandle { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("subscription_id")]
    public int? SubscriptionId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("recurring")]
    public bool? Recurring { get; init; }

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

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("price_point_id")]
    public int? PricePointId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("price_point_handle")]
    public string? PricePointHandle { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("price_point_type")]
    public PricePointType? PricePointType { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("price_point_name")]
    public string? PricePointName { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_family_id")]
    public int? ProductFamilyId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_family_handle")]
    public string? ProductFamilyHandle { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("use_site_exchange_rate")]
    public bool? UseSiteExchangeRate { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("allow_fractional_quantities")]
    public bool? AllowFractionalQuantities { get; init; }

    /// <summary>
    /// (Optional) Object that will be returned if the <c>include=subscription</c> query param is provided.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("subscription")]
    public SubscriptionComponentSubscription? Subscription { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("historic_usages")]
    public IReadOnlyList<HistoricUsage>? HistoricUsages { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("display_on_hosted_page")]
    public bool? DisplayOnHostedPage { get; init; }

    /// <summary>
    /// The numerical interval. e.g., an interval of '30' coupled with an interval_unit of day would mean this component price point would renew every 30 days. This property is only available for sites with Multifrequency enabled.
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

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(SubscriptionComponent? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Id.ValueEquals(other.Id)
            && Name.ValueEquals(other.Name)
            && Kind.ValueEquals(other.Kind)
            && UnitName.ValueEquals(other.UnitName)
            && Enabled.ValueEquals(other.Enabled)
            && UnitBalance.ValueEquals(other.UnitBalance)
            && Currency.ValueEquals(other.Currency)
            && AllocatedQuantity.ValueEquals(other.AllocatedQuantity)
            && PricingScheme.ValueEquals(other.PricingScheme)
            && ComponentId.ValueEquals(other.ComponentId)
            && ComponentHandle.ValueEquals(other.ComponentHandle)
            && SubscriptionId.ValueEquals(other.SubscriptionId)
            && Recurring.ValueEquals(other.Recurring)
            && UpgradeCharge.ValueEquals(other.UpgradeCharge)
            && DowngradeCredit.ValueEquals(other.DowngradeCredit)
            && ArchivedAt.ValueEquals(other.ArchivedAt)
            && PricePointId.ValueEquals(other.PricePointId)
            && PricePointHandle.ValueEquals(other.PricePointHandle)
            && PricePointType.ValueEquals(other.PricePointType)
            && PricePointName.ValueEquals(other.PricePointName)
            && ProductFamilyId.ValueEquals(other.ProductFamilyId)
            && ProductFamilyHandle.ValueEquals(other.ProductFamilyHandle)
            && CreatedAt.ValueEquals(other.CreatedAt)
            && UpdatedAt.ValueEquals(other.UpdatedAt)
            && UseSiteExchangeRate.ValueEquals(other.UseSiteExchangeRate)
            && Description.ValueEquals(other.Description)
            && AllowFractionalQuantities.ValueEquals(other.AllowFractionalQuantities)
            && Subscription.ValueEquals(other.Subscription)
            && HistoricUsages.ValueEquals(other.HistoricUsages)
            && DisplayOnHostedPage.ValueEquals(other.DisplayOnHostedPage)
            && Interval.ValueEquals(other.Interval)
            && IntervalUnit.ValueEquals(other.IntervalUnit)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Id);
        hash.AddValue(Name);
        hash.AddValue(Kind);
        hash.AddValue(UnitName);
        hash.AddValue(Enabled);
        hash.AddValue(UnitBalance);
        hash.AddValue(Currency);
        hash.AddValue(AllocatedQuantity);
        hash.AddValue(PricingScheme);
        hash.AddValue(ComponentId);
        hash.AddValue(ComponentHandle);
        hash.AddValue(SubscriptionId);
        hash.AddValue(Recurring);
        hash.AddValue(UpgradeCharge);
        hash.AddValue(DowngradeCredit);
        hash.AddValue(ArchivedAt);
        hash.AddValue(PricePointId);
        hash.AddValue(PricePointHandle);
        hash.AddValue(PricePointType);
        hash.AddValue(PricePointName);
        hash.AddValue(ProductFamilyId);
        hash.AddValue(ProductFamilyHandle);
        hash.AddValue(CreatedAt);
        hash.AddValue(UpdatedAt);
        hash.AddValue(UseSiteExchangeRate);
        hash.AddValue(Description);
        hash.AddValue(AllowFractionalQuantities);
        hash.AddValue(Subscription);
        hash.AddValue(HistoricUsages);
        hash.AddValue(DisplayOnHostedPage);
        hash.AddValue(Interval);
        hash.AddValue(IntervalUnit);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
