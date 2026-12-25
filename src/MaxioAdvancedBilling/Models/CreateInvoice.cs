using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.Enums;

namespace MaxioAdvancedBilling.Models;

public record CreateInvoice
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("line_items")]
    public IReadOnlyList<CreateInvoiceItem>? LineItems { get; init; }

    /// <summary>
    /// Date on which the invoice will be issued (format YYYY-MM-DD). This date is interpreted and validated in your site's time zone. It must be today or a date in the past — future dates are not accepted. If omitted, defaults to today in your site's time zone.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("issue_date")]
    public DateTimeOffset? IssueDate { get; init; }

    /// <summary>
    /// By default, invoices will be created with a due date matching the date of invoice creation. If a different due date is desired, the net_terms parameter can be sent indicating the number of days in advance the due date should be.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("net_terms")]
    public int? NetTerms { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payment_instructions")]
    public string? PaymentInstructions { get; init; }

    /// <summary>
    /// A custom memo can be sent to override the site's default.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("memo")]
    public string? Memo { get; init; }

    /// <summary>
    /// Overrides the defaults for the site.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("seller_address")]
    public CreateInvoiceAddress? SellerAddress { get; init; }

    /// <summary>
    /// Overrides the default for the customer.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("billing_address")]
    public CreateInvoiceAddress? BillingAddress { get; init; }

    /// <summary>
    /// Overrides the default for the customer.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("shipping_address")]
    public CreateInvoiceAddress? ShippingAddress { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("coupons")]
    public IReadOnlyList<CreateInvoiceCoupon>? Coupons { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("status")]
    public CreateInvoiceStatus? Status { get; init; } = CreateInvoiceStatus.Open;

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(CreateInvoice? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return LineItems.ValueEquals(other.LineItems)
            && IssueDate.ValueEquals(other.IssueDate)
            && NetTerms.ValueEquals(other.NetTerms)
            && PaymentInstructions.ValueEquals(other.PaymentInstructions)
            && Memo.ValueEquals(other.Memo)
            && SellerAddress.ValueEquals(other.SellerAddress)
            && BillingAddress.ValueEquals(other.BillingAddress)
            && ShippingAddress.ValueEquals(other.ShippingAddress)
            && Coupons.ValueEquals(other.Coupons)
            && Status.ValueEquals(other.Status)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(LineItems);
        hash.AddValue(IssueDate);
        hash.AddValue(NetTerms);
        hash.AddValue(PaymentInstructions);
        hash.AddValue(Memo);
        hash.AddValue(SellerAddress);
        hash.AddValue(BillingAddress);
        hash.AddValue(ShippingAddress);
        hash.AddValue(Coupons);
        hash.AddValue(Status);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
