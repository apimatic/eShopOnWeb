using System;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record PrepaymentAccountBalanceChanged
{
    [JsonPropertyName("reason")]
    public required string Reason
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("prepayment_account_balance_in_cents")]
    public required long PrepaymentAccountBalanceInCents { get; init; }

    [JsonPropertyName("prepayment_balance_change_in_cents")]
    public required long PrepaymentBalanceChangeInCents { get; init; }

    [JsonPropertyName("currency_code")]
    public required string CurrencyCode
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];
}
