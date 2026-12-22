using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// A Maxio subscription. Only the fields this integration surfaces are modelled.
/// </summary>
public class MaxioSubscription
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    /// <summary>
    /// Lifecycle state, for example "active", "trialing", "past_due", "canceled" or "expired".
    /// </summary>
    [JsonPropertyName("state")]
    public string? State { get; set; }

    /// <summary>App-supplied external key. eShopOnWeb derives one per user and plan.</summary>
    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("current_period_started_at")]
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    /// <summary>End of the current billing period.</summary>
    [JsonPropertyName("current_period_ends_at")]
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    /// <summary>The date the subscription is next billed — the "next billing date".</summary>
    [JsonPropertyName("next_assessment_at")]
    public DateTimeOffset? NextAssessmentAt { get; set; }

    [JsonPropertyName("canceled_at")]
    public DateTimeOffset? CanceledAt { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    /// <summary>Recurring amount for the subscription, in cents.</summary>
    [JsonPropertyName("product_price_in_cents")]
    public long ProductPriceInCents { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("product")]
    public MaxioPlan? Product { get; set; }

    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }

    /// <summary>True when the subscription is no longer a live billing relationship.</summary>
    [JsonIgnore]
    public bool IsTerminated =>
        string.Equals(State, "canceled", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(State, "expired", StringComparison.OrdinalIgnoreCase);
}