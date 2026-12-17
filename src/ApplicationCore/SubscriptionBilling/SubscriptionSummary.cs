using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public record SubscriptionSummary
{
    [JsonPropertyName("subscriptionId")]
    public int? SubscriptionId { get; init; }

    [JsonPropertyName("reference")]
    public string? Reference { get; init; }

    [JsonPropertyName("planHandle")]
    public string? PlanHandle { get; init; }

    [JsonPropertyName("planName")]
    public string? PlanName { get; init; }

    [JsonPropertyName("priceInCents")]
    public long? PriceInCents { get; init; }

    [JsonPropertyName("state")]
    public string? State { get; init; }

    [JsonPropertyName("nextBillingDate")]
    public DateTimeOffset? NextBillingDate { get; init; }

    [JsonPropertyName("nextAssessmentAt")]
    public DateTimeOffset? NextAssessmentAt { get; init; }

    [JsonPropertyName("currentPeriodEndsAt")]
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }

    [JsonPropertyName("activatedAt")]
    public DateTimeOffset? ActivatedAt { get; init; }
}
