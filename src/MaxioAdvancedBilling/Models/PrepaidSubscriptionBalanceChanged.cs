using System;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record PrepaidSubscriptionBalanceChanged
{
    [JsonPropertyName("reason")]
    public required string Reason
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("current_account_balance_in_cents")]
    public required long CurrentAccountBalanceInCents { get; init; }

    [JsonPropertyName("prepayment_account_balance_in_cents")]
    public required long PrepaymentAccountBalanceInCents { get; init; }

    [JsonPropertyName("current_usage_amount_in_cents")]
    public required long CurrentUsageAmountInCents { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];
}
