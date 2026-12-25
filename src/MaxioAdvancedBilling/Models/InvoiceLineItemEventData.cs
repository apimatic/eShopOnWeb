using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record InvoiceLineItemEventData
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("uid")]
    public string? Uid { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("quantity")]
    public int? Quantity { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("quantity_delta")]
    public int? QuantityDelta { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("unit_price")]
    public string? UnitPrice { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("period_range_start")]
    public string? PeriodRangeStart { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("period_range_end")]
    public string? PeriodRangeEnd { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("amount")]
    public string? Amount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("line_references")]
    public string? LineReferences { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("pricing_details_index")]
    public int? PricingDetailsIndex { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("pricing_details")]
    public IReadOnlyList<InvoiceLineItemPricingDetail>? PricingDetails { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("tax_code")]
    public string? TaxCode { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("tax_amount")]
    public string? TaxAmount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_id")]
    public int? ProductId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_price_point_id")]
    public int? ProductPricePointId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("price_point_id")]
    public int? PricePointId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("component_id")]
    public int? ComponentId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("billing_schedule_item_id")]
    public int? BillingScheduleItemId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("custom_item")]
    public bool? CustomItem { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(InvoiceLineItemEventData? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Uid.ValueEquals(other.Uid)
            && Title.ValueEquals(other.Title)
            && Description.ValueEquals(other.Description)
            && Quantity.ValueEquals(other.Quantity)
            && QuantityDelta.ValueEquals(other.QuantityDelta)
            && UnitPrice.ValueEquals(other.UnitPrice)
            && PeriodRangeStart.ValueEquals(other.PeriodRangeStart)
            && PeriodRangeEnd.ValueEquals(other.PeriodRangeEnd)
            && Amount.ValueEquals(other.Amount)
            && LineReferences.ValueEquals(other.LineReferences)
            && PricingDetailsIndex.ValueEquals(other.PricingDetailsIndex)
            && PricingDetails.ValueEquals(other.PricingDetails)
            && TaxCode.ValueEquals(other.TaxCode)
            && TaxAmount.ValueEquals(other.TaxAmount)
            && ProductId.ValueEquals(other.ProductId)
            && ProductPricePointId.ValueEquals(other.ProductPricePointId)
            && PricePointId.ValueEquals(other.PricePointId)
            && ComponentId.ValueEquals(other.ComponentId)
            && BillingScheduleItemId.ValueEquals(other.BillingScheduleItemId)
            && CustomItem.ValueEquals(other.CustomItem)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Uid);
        hash.AddValue(Title);
        hash.AddValue(Description);
        hash.AddValue(Quantity);
        hash.AddValue(QuantityDelta);
        hash.AddValue(UnitPrice);
        hash.AddValue(PeriodRangeStart);
        hash.AddValue(PeriodRangeEnd);
        hash.AddValue(Amount);
        hash.AddValue(LineReferences);
        hash.AddValue(PricingDetailsIndex);
        hash.AddValue(PricingDetails);
        hash.AddValue(TaxCode);
        hash.AddValue(TaxAmount);
        hash.AddValue(ProductId);
        hash.AddValue(ProductPricePointId);
        hash.AddValue(PricePointId);
        hash.AddValue(ComponentId);
        hash.AddValue(BillingScheduleItemId);
        hash.AddValue(CustomItem);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
