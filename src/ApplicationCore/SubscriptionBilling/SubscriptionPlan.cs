using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public record SubscriptionPlan
{
    [JsonPropertyName("planHandle")]
    public string PlanHandle { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("priceInCents")]
    public long? PriceInCents { get; init; }

    [JsonPropertyName("interval")]
    public int? Interval { get; init; }

    [JsonPropertyName("intervalUnit")]
    public string? IntervalUnit { get; init; }

    [JsonPropertyName("productPricePointId")]
    public int? ProductPricePointId { get; init; }

    [JsonPropertyName("productPricePointHandle")]
    public string? ProductPricePointHandle { get; init; }

    [JsonPropertyName("requireCreditCard")]
    public bool? RequireCreditCard { get; init; }
}
