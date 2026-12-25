using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record ProformaInvoiceIssued
{
    [JsonPropertyName("uid")]
    public required string Uid
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("number")]
    public required string Number
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("role")]
    public required string Role
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("delivery_date")]
    public required DateTimeOffset DeliveryDate { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("due_amount")]
    public required string DueAmount
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("paid_amount")]
    public required string PaidAmount
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("tax_amount")]
    public required string TaxAmount
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("total_amount")]
    public required string TotalAmount
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("product_name")]
    public required string ProductName
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("line_items")]
    public required IReadOnlyList<InvoiceLineItemEventData> LineItems
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(ProformaInvoiceIssued? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Uid.ValueEquals(other.Uid)
            && Number.ValueEquals(other.Number)
            && Role.ValueEquals(other.Role)
            && DeliveryDate.ValueEquals(other.DeliveryDate)
            && CreatedAt.ValueEquals(other.CreatedAt)
            && DueAmount.ValueEquals(other.DueAmount)
            && PaidAmount.ValueEquals(other.PaidAmount)
            && TaxAmount.ValueEquals(other.TaxAmount)
            && TotalAmount.ValueEquals(other.TotalAmount)
            && ProductName.ValueEquals(other.ProductName)
            && LineItems.ValueEquals(other.LineItems)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Uid);
        hash.AddValue(Number);
        hash.AddValue(Role);
        hash.AddValue(DeliveryDate);
        hash.AddValue(CreatedAt);
        hash.AddValue(DueAmount);
        hash.AddValue(PaidAmount);
        hash.AddValue(TaxAmount);
        hash.AddValue(TotalAmount);
        hash.AddValue(ProductName);
        hash.AddValue(LineItems);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
