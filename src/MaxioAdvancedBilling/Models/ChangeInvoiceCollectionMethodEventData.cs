using System;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

/// <summary>
/// Example schema for an <c>change_invoice_collection_method</c> event
/// </summary>
public record ChangeInvoiceCollectionMethodEventData
{
    /// <summary>
    /// The previous collection method of the invoice.
    /// </summary>
    [JsonPropertyName("from_collection_method")]
    public required string FromCollectionMethod
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// The new collection method of the invoice.
    /// </summary>
    [JsonPropertyName("to_collection_method")]
    public required string ToCollectionMethod
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];
}
