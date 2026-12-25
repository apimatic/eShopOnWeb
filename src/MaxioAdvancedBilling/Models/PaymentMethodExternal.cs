using System;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.Enums;

namespace MaxioAdvancedBilling.Models;

public record PaymentMethodExternal
{
    [JsonPropertyName("details")]
    public required string? Details { get; init; }

    [JsonPropertyName("kind")]
    public required string Kind
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("memo")]
    public required string? Memo { get; init; }

    [JsonPropertyName("type")]
    public required InvoiceEventPaymentMethod Type
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];
}
