using System;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record CreditAccountBalanceChanged
{
    [JsonPropertyName("reason")]
    public required string Reason
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("service_credit_account_balance_in_cents")]
    public required long ServiceCreditAccountBalanceInCents { get; init; }

    [JsonPropertyName("service_credit_balance_change_in_cents")]
    public required long ServiceCreditBalanceChangeInCents { get; init; }

    [JsonPropertyName("currency_code")]
    public required string CurrencyCode
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("at_time")]
    public required DateTimeOffset AtTime { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];
}
