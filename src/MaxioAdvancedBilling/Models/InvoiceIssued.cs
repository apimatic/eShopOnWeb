using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record InvoiceIssued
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

    [JsonPropertyName("due_date")]
    public required DateTimeOffset? DueDate { get; init; }

    /// <summary>
    /// Invoice issue date. Can be an empty string if value is missing.
    /// </summary>
    [JsonPropertyName("issue_date")]
    public required string IssueDate
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// Paid date. Can be an empty string if value is missing.
    /// </summary>
    [JsonPropertyName("paid_date")]
    public required string PaidDate
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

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

    [JsonPropertyName("refund_amount")]
    public required string RefundAmount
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

    [JsonPropertyName("status_amount")]
    public required string StatusAmount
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

    [JsonPropertyName("consolidation_level")]
    public required string ConsolidationLevel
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

    public virtual bool Equals(InvoiceIssued? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Uid.ValueEquals(other.Uid)
            && Number.ValueEquals(other.Number)
            && Role.ValueEquals(other.Role)
            && DueDate.ValueEquals(other.DueDate)
            && IssueDate.ValueEquals(other.IssueDate)
            && PaidDate.ValueEquals(other.PaidDate)
            && DueAmount.ValueEquals(other.DueAmount)
            && PaidAmount.ValueEquals(other.PaidAmount)
            && TaxAmount.ValueEquals(other.TaxAmount)
            && RefundAmount.ValueEquals(other.RefundAmount)
            && TotalAmount.ValueEquals(other.TotalAmount)
            && StatusAmount.ValueEquals(other.StatusAmount)
            && ProductName.ValueEquals(other.ProductName)
            && ConsolidationLevel.ValueEquals(other.ConsolidationLevel)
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
        hash.AddValue(DueDate);
        hash.AddValue(IssueDate);
        hash.AddValue(PaidDate);
        hash.AddValue(DueAmount);
        hash.AddValue(PaidAmount);
        hash.AddValue(TaxAmount);
        hash.AddValue(RefundAmount);
        hash.AddValue(TotalAmount);
        hash.AddValue(StatusAmount);
        hash.AddValue(ProductName);
        hash.AddValue(ConsolidationLevel);
        hash.AddValue(LineItems);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
