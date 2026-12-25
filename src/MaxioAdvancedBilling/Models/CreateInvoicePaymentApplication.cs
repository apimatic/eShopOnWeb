using System;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record CreateInvoicePaymentApplication
{
    /// <summary>
    /// Unique identifier for the invoice. It has the prefix "inv_" followed by alphanumeric characters.
    /// </summary>
    [JsonPropertyName("invoice_uid")]
    public required string InvoiceUid
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// Dollar amount of the invoice payment (eg. "10.50" =&gt; $10.50).
    /// </summary>
    [JsonPropertyName("amount")]
    public required string Amount
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];
}
