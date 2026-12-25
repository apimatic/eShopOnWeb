using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;

namespace MaxioAdvancedBilling.Models;

public record CreateMultiInvoicePayment
{
    /// <summary>
    /// A description to be attached to the payment.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("memo")]
    public string? Memo { get; init; }

    /// <summary>
    /// Additional information related to the payment method (eg. Check #).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("details")]
    public string? Details { get; init; }

    /// <summary>
    /// The type of payment method used. Defaults to other.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("method")]
    public InvoicePaymentMethodType? Method { get; init; }

    /// <summary>
    /// Dollar amount of the sum of the invoices payment (eg. "10.50" =&gt; $10.50).
    /// </summary>
    [JsonPropertyName("amount")]
    public required AmountCreateMultiInvoicePayment Amount
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// Date reflecting when the payment was received from a customer. Must be in the past.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("received_on")]
    public string? ReceivedOn { get; init; }

    [JsonPropertyName("applications")]
    public required IReadOnlyList<CreateInvoicePaymentApplication> Applications
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(CreateMultiInvoicePayment? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Memo.ValueEquals(other.Memo)
            && Details.ValueEquals(other.Details)
            && Method.ValueEquals(other.Method)
            && Amount.ValueEquals(other.Amount)
            && ReceivedOn.ValueEquals(other.ReceivedOn)
            && Applications.ValueEquals(other.Applications)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Memo);
        hash.AddValue(Details);
        hash.AddValue(Method);
        hash.AddValue(Amount);
        hash.AddValue(ReceivedOn);
        hash.AddValue(Applications);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
