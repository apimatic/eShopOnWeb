using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Dto;

/// <summary>Wire shape of a Maxio subscription. Field names follow the Maxio OpenAPI specification.</summary>
public class MaxioSubscription
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("product_price_in_cents")]
    public int ProductPriceInCents { get; set; }

    [JsonPropertyName("current_period_started_at")]
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    [JsonPropertyName("current_period_ends_at")]
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    [JsonPropertyName("next_assessment_at")]
    public DateTimeOffset? NextAssessmentAt { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("activated_at")]
    public DateTimeOffset? ActivatedAt { get; set; }

    [JsonPropertyName("canceled_at")]
    public DateTimeOffset? CanceledAt { get; set; }

    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }

    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; set; }
}

/// <summary>Response envelope for subscription list endpoints ({ "subscription": { ... } } per item).</summary>
public class MaxioSubscriptionEnvelope
{
    [JsonPropertyName("subscription")]
    public MaxioSubscription? Subscription { get; set; }
}

/// <summary>Request body for POST /subscriptions.json (Create-Subscription-Request).</summary>
public class MaxioCreateSubscriptionRequest
{
    [JsonPropertyName("subscription")]
    public required MaxioCreateSubscription Subscription { get; init; }
}

/// <summary>
/// Subscription attributes accepted by POST /subscriptions.json (Create-Subscription schema).
/// An existing customer is identified by customer_id (or customer_reference); the plan is
/// identified by product_handle (or product_id).
/// </summary>
public class MaxioCreateSubscription
{
    [JsonPropertyName("product_handle")]
    public string? ProductHandle { get; init; }

    [JsonPropertyName("product_id")]
    public long? ProductId { get; init; }

    [JsonPropertyName("customer_id")]
    public long? CustomerId { get; init; }

    [JsonPropertyName("customer_reference")]
    public string? CustomerReference { get; init; }

    /// <summary>
    /// Optional (Create-Subscription schema): "automatic", "remittance", or "prepaid".
    /// When omitted, the site default applies.
    /// </summary>
    [JsonPropertyName("payment_collection_method")]
    public string? PaymentCollectionMethod { get; init; }
}