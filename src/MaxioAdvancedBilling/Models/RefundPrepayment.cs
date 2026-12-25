using System;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.AnyOf;

namespace MaxioAdvancedBilling.Models;

public record RefundPrepayment
{
    /// <summary>
    /// <c>amount</c> is not required if you pass <c>amount_in_cents</c>.
    /// </summary>
    [JsonPropertyName("amount_in_cents")]
    public required long? AmountInCents { get; init; }

    /// <summary>
    /// <c>amount_in_cents</c> is not required if you pass <c>amount</c>.
    /// </summary>
    [JsonPropertyName("amount")]
    public required AmountRefundPrepayment Amount
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("memo")]
    [MinLength(1)]
    public required string Memo
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// Specify the type of refund you wish to initiate. When the prepayment is external, the <c>external</c> flag is optional. But if the prepayment was made through a payment profile, the <c>external</c> flag is required.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("external")]
    public bool? External { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];
}
