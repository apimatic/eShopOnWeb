using System;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record ComponentPricePointCurrencyOverageResponse
{
    /// <summary>
    /// Extends a component price point with currency overage prices.
    /// </summary>
    [JsonPropertyName("price_point")]
    public required CurrencyOveragePrices PricePoint
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];
}
