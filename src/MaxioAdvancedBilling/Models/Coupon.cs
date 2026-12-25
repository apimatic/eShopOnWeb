using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.Enums;

namespace MaxioAdvancedBilling.Models;

public record Coupon
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("id")]
    public int? Id { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("code")]
    public string? Code { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("amount")]
    public double? Amount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("amount_in_cents")]
    public long? AmountInCents { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_family_id")]
    public int? ProductFamilyId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_family_name")]
    public string? ProductFamilyName { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("start_date")]
    public DateTimeOffset? StartDate { get; init; }

    /// <summary>
    /// After the given time, this coupon code will be invalid for new signups. Recurring discounts started before this date will continue to recur even after this date.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("end_date")]
    public DateTimeOffset? EndDate { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("percentage")]
    public string? Percentage { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("recurring")]
    public bool? Recurring { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("recurring_scheme")]
    public RecurringScheme? RecurringScheme { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("duration_period_count")]
    public int? DurationPeriodCount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("duration_interval")]
    public int? DurationInterval { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("duration_interval_unit")]
    public string? DurationIntervalUnit { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("duration_interval_span")]
    public string? DurationIntervalSpan { get; init; }

    /// <summary>
    /// If set to true, discount is not limited (credits will carry forward to next billing).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("allow_negative_balance")]
    public bool? AllowNegativeBalance { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("conversion_limit")]
    public string? ConversionLimit { get; init; }

    /// <summary>
    /// A stackable coupon can be combined with other coupons on a Subscription.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("stackable")]
    public bool? Stackable { get; init; }

    /// <summary>
    /// Applicable only to stackable coupons. For <c>compound</c>, Percentage-based discounts will be calculated against the remaining price, after prior discounts have been calculated. For <c>full-price</c>, Percentage-based discounts will always be calculated against the original item price, before other discounts are applied.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("compounding_strategy")]
    public CompoundingStrategy? CompoundingStrategy { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("use_site_exchange_rate")]
    public bool? UseSiteExchangeRate { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("discount_type")]
    public DiscountType? DiscountType { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("exclude_mid_period_allocations")]
    public bool? ExcludeMidPeriodAllocations { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("apply_on_cancel_at_end_of_period")]
    public bool? ApplyOnCancelAtEndOfPeriod { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("apply_on_subscription_expiration")]
    public bool? ApplyOnSubscriptionExpiration { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("coupon_restrictions")]
    public IReadOnlyList<CouponRestriction>? CouponRestrictions { get; init; }

    /// <summary>
    /// Returned in read, find, and list endpoints if the query parameter is provided.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("currency_prices")]
    public IReadOnlyList<CouponCurrency>? CurrencyPrices { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(Coupon? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Id.ValueEquals(other.Id)
            && Name.ValueEquals(other.Name)
            && Code.ValueEquals(other.Code)
            && Description.ValueEquals(other.Description)
            && Amount.ValueEquals(other.Amount)
            && AmountInCents.ValueEquals(other.AmountInCents)
            && ProductFamilyId.ValueEquals(other.ProductFamilyId)
            && ProductFamilyName.ValueEquals(other.ProductFamilyName)
            && StartDate.ValueEquals(other.StartDate)
            && EndDate.ValueEquals(other.EndDate)
            && Percentage.ValueEquals(other.Percentage)
            && Recurring.ValueEquals(other.Recurring)
            && RecurringScheme.ValueEquals(other.RecurringScheme)
            && DurationPeriodCount.ValueEquals(other.DurationPeriodCount)
            && DurationInterval.ValueEquals(other.DurationInterval)
            && DurationIntervalUnit.ValueEquals(other.DurationIntervalUnit)
            && DurationIntervalSpan.ValueEquals(other.DurationIntervalSpan)
            && AllowNegativeBalance.ValueEquals(other.AllowNegativeBalance)
            && ArchivedAt.ValueEquals(other.ArchivedAt)
            && ConversionLimit.ValueEquals(other.ConversionLimit)
            && Stackable.ValueEquals(other.Stackable)
            && CompoundingStrategy.ValueEquals(other.CompoundingStrategy)
            && UseSiteExchangeRate.ValueEquals(other.UseSiteExchangeRate)
            && CreatedAt.ValueEquals(other.CreatedAt)
            && UpdatedAt.ValueEquals(other.UpdatedAt)
            && DiscountType.ValueEquals(other.DiscountType)
            && ExcludeMidPeriodAllocations.ValueEquals(other.ExcludeMidPeriodAllocations)
            && ApplyOnCancelAtEndOfPeriod.ValueEquals(other.ApplyOnCancelAtEndOfPeriod)
            && ApplyOnSubscriptionExpiration.ValueEquals(other.ApplyOnSubscriptionExpiration)
            && CouponRestrictions.ValueEquals(other.CouponRestrictions)
            && CurrencyPrices.ValueEquals(other.CurrencyPrices)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Id);
        hash.AddValue(Name);
        hash.AddValue(Code);
        hash.AddValue(Description);
        hash.AddValue(Amount);
        hash.AddValue(AmountInCents);
        hash.AddValue(ProductFamilyId);
        hash.AddValue(ProductFamilyName);
        hash.AddValue(StartDate);
        hash.AddValue(EndDate);
        hash.AddValue(Percentage);
        hash.AddValue(Recurring);
        hash.AddValue(RecurringScheme);
        hash.AddValue(DurationPeriodCount);
        hash.AddValue(DurationInterval);
        hash.AddValue(DurationIntervalUnit);
        hash.AddValue(DurationIntervalSpan);
        hash.AddValue(AllowNegativeBalance);
        hash.AddValue(ArchivedAt);
        hash.AddValue(ConversionLimit);
        hash.AddValue(Stackable);
        hash.AddValue(CompoundingStrategy);
        hash.AddValue(UseSiteExchangeRate);
        hash.AddValue(CreatedAt);
        hash.AddValue(UpdatedAt);
        hash.AddValue(DiscountType);
        hash.AddValue(ExcludeMidPeriodAllocations);
        hash.AddValue(ApplyOnCancelAtEndOfPeriod);
        hash.AddValue(ApplyOnSubscriptionExpiration);
        hash.AddValue(CouponRestrictions);
        hash.AddValue(CurrencyPrices);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
