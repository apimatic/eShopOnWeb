using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.Enums;

namespace MaxioAdvancedBilling.Models;

public record ProformaInvoice
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("uid")]
    public string? Uid { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("site_id")]
    public int? SiteId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("customer_id")]
    public int? CustomerId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("subscription_id")]
    public int? SubscriptionId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("number")]
    public int? Number { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("sequence_number")]
    public int? SequenceNumber { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("delivery_date")]
    public DateTimeOffset? DeliveryDate { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("status")]
    public ProformaInvoiceStatus? Status { get; init; }

    /// <summary>
    /// The type of payment collection to be used in the subscription. For legacy Statements Architecture valid options are - <c>invoice</c>, <c>automatic</c>. For current Relationship Invoicing Architecture valid options are - <c>remittance</c>, <c>automatic</c>, <c>prepaid</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("collection_method")]
    public CollectionMethod? CollectionMethod { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payment_instructions")]
    public string? PaymentInstructions { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("currency")]
    public string? Currency { get; init; }

    /// <summary>
    /// Consolidation level of the invoice, which is applicable to invoice consolidation. It will hold one of the following values:
    /// <list type="bullet">
    ///   <item><description>"none": A normal invoice with no consolidation.</description></item>
    ///   <item><description>"child": An invoice segment which has been combined into a consolidated invoice.</description></item>
    ///   <item><description>"parent": A consolidated invoice, whose contents are composed of invoice segments.</description></item>
    /// </list>
    /// <para>
    /// "Parent" invoices do not have lines of their own, but they have subtotals and totals which aggregate the member invoice segments.
    /// </para>
    /// <para>
    /// See also the <see href="https://maxio.zendesk.com/hc/en-us/articles/24252269909389-Invoice-Consolidation">invoice consolidation documentation</see>.
    /// </para>
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("consolidation_level")]
    public InvoiceConsolidationLevel? ConsolidationLevel { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_name")]
    public string? ProductName { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_family_name")]
    public string? ProductFamilyName { get; init; }

    /// <summary>
    /// 'proforma' value is deprecated in favor of proforma_adhoc and proforma_automatic.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("role")]
    public ProformaInvoiceRole? Role { get; init; }

    /// <summary>
    /// Information about the seller (merchant) listed on the masthead of the invoice.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("seller")]
    public InvoiceSeller? Seller { get; init; }

    /// <summary>
    /// Information about the customer who is owner or recipient of the invoiced subscription.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("customer")]
    public InvoiceCustomer? Customer { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("memo")]
    public string? Memo { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("billing_address")]
    public InvoiceAddress? BillingAddress { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("shipping_address")]
    public InvoiceAddress? ShippingAddress { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("subtotal_amount")]
    public string? SubtotalAmount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("discount_amount")]
    public string? DiscountAmount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("tax_amount")]
    public string? TaxAmount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("total_amount")]
    public string? TotalAmount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("credit_amount")]
    public string? CreditAmount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("paid_amount")]
    public string? PaidAmount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("refund_amount")]
    public string? RefundAmount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("due_amount")]
    public string? DueAmount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("line_items")]
    public IReadOnlyList<InvoiceLineItem>? LineItems { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("discounts")]
    public IReadOnlyList<ProformaInvoiceDiscount>? Discounts { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("taxes")]
    public IReadOnlyList<ProformaInvoiceTax>? Taxes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("credits")]
    public IReadOnlyList<ProformaInvoiceCredit>? Credits { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payments")]
    public IReadOnlyList<ProformaInvoicePayment>? Payments { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("custom_fields")]
    public IReadOnlyList<InvoiceCustomField>? CustomFields { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("public_url")]
    public string? PublicUrl { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("available_actions")]
    public AvailableActions? AvailableActions { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(ProformaInvoice? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Uid.ValueEquals(other.Uid)
            && SiteId.ValueEquals(other.SiteId)
            && CustomerId.ValueEquals(other.CustomerId)
            && SubscriptionId.ValueEquals(other.SubscriptionId)
            && Number.ValueEquals(other.Number)
            && SequenceNumber.ValueEquals(other.SequenceNumber)
            && CreatedAt.ValueEquals(other.CreatedAt)
            && DeliveryDate.ValueEquals(other.DeliveryDate)
            && Status.ValueEquals(other.Status)
            && CollectionMethod.ValueEquals(other.CollectionMethod)
            && PaymentInstructions.ValueEquals(other.PaymentInstructions)
            && Currency.ValueEquals(other.Currency)
            && ConsolidationLevel.ValueEquals(other.ConsolidationLevel)
            && ProductName.ValueEquals(other.ProductName)
            && ProductFamilyName.ValueEquals(other.ProductFamilyName)
            && Role.ValueEquals(other.Role)
            && Seller.ValueEquals(other.Seller)
            && Customer.ValueEquals(other.Customer)
            && Memo.ValueEquals(other.Memo)
            && BillingAddress.ValueEquals(other.BillingAddress)
            && ShippingAddress.ValueEquals(other.ShippingAddress)
            && SubtotalAmount.ValueEquals(other.SubtotalAmount)
            && DiscountAmount.ValueEquals(other.DiscountAmount)
            && TaxAmount.ValueEquals(other.TaxAmount)
            && TotalAmount.ValueEquals(other.TotalAmount)
            && CreditAmount.ValueEquals(other.CreditAmount)
            && PaidAmount.ValueEquals(other.PaidAmount)
            && RefundAmount.ValueEquals(other.RefundAmount)
            && DueAmount.ValueEquals(other.DueAmount)
            && LineItems.ValueEquals(other.LineItems)
            && Discounts.ValueEquals(other.Discounts)
            && Taxes.ValueEquals(other.Taxes)
            && Credits.ValueEquals(other.Credits)
            && Payments.ValueEquals(other.Payments)
            && CustomFields.ValueEquals(other.CustomFields)
            && PublicUrl.ValueEquals(other.PublicUrl)
            && AvailableActions.ValueEquals(other.AvailableActions)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Uid);
        hash.AddValue(SiteId);
        hash.AddValue(CustomerId);
        hash.AddValue(SubscriptionId);
        hash.AddValue(Number);
        hash.AddValue(SequenceNumber);
        hash.AddValue(CreatedAt);
        hash.AddValue(DeliveryDate);
        hash.AddValue(Status);
        hash.AddValue(CollectionMethod);
        hash.AddValue(PaymentInstructions);
        hash.AddValue(Currency);
        hash.AddValue(ConsolidationLevel);
        hash.AddValue(ProductName);
        hash.AddValue(ProductFamilyName);
        hash.AddValue(Role);
        hash.AddValue(Seller);
        hash.AddValue(Customer);
        hash.AddValue(Memo);
        hash.AddValue(BillingAddress);
        hash.AddValue(ShippingAddress);
        hash.AddValue(SubtotalAmount);
        hash.AddValue(DiscountAmount);
        hash.AddValue(TaxAmount);
        hash.AddValue(TotalAmount);
        hash.AddValue(CreditAmount);
        hash.AddValue(PaidAmount);
        hash.AddValue(RefundAmount);
        hash.AddValue(DueAmount);
        hash.AddValue(LineItems);
        hash.AddValue(Discounts);
        hash.AddValue(Taxes);
        hash.AddValue(Credits);
        hash.AddValue(Payments);
        hash.AddValue(CustomFields);
        hash.AddValue(PublicUrl);
        hash.AddValue(AvailableActions);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
