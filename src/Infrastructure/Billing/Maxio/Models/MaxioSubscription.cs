using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;

/// <summary>Spec schema <c>Subscription-Response</c>.</summary>
public sealed class MaxioSubscriptionResponse
{
    [JsonPropertyName("subscription")]
    public MaxioSubscription? Subscription { get; set; }
}

/// <summary>Spec schema <c>Subscription</c> (the subset this integration reads).</summary>
public sealed class MaxioSubscription
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    /// <summary>Spec enum <c>Subscription-State</c>, kept as a string so new states do not break deserialization.</summary>
    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("balance_in_cents")]
    public long? BalanceInCents { get; set; }

    [JsonPropertyName("product_price_in_cents")]
    public long? ProductPriceInCents { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("current_period_started_at")]
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    [JsonPropertyName("current_period_ends_at")]
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    [JsonPropertyName("next_assessment_at")]
    public DateTimeOffset? NextAssessmentAt { get; set; }

    [JsonPropertyName("activated_at")]
    public DateTimeOffset? ActivatedAt { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("canceled_at")]
    public DateTimeOffset? CanceledAt { get; set; }

    /// <summary>Spec enum <c>Collection-Method</c>.</summary>
    [JsonPropertyName("payment_collection_method")]
    public string? PaymentCollectionMethod { get; set; }

    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }

    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; set; }
}

/// <summary>Spec schema <c>Create-Subscription-Request</c>.</summary>
public sealed class MaxioCreateSubscriptionRequest
{
    [JsonPropertyName("subscription")]
    public required MaxioCreateSubscription Subscription { get; set; }
}

/// <summary>Spec schema <c>Create-Subscription</c> (the fields this integration sends; unset fields are omitted).</summary>
public sealed class MaxioCreateSubscription
{
    /// <summary>API handle of the product. The spec recommends it over <c>product_id</c>.</summary>
    [JsonPropertyName("product_handle")]
    public string? ProductHandle { get; set; }

    /// <summary>Used only for a product that has no handle.</summary>
    [JsonPropertyName("product_id")]
    public long? ProductId { get; set; }

    [JsonPropertyName("customer_id")]
    public required long CustomerId { get; set; }

    /// <summary>Our identifier for the subscription. Maxio enforces uniqueness of this value per site.</summary>
    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    /// <summary>Spec enum <c>Collection-Method</c>.</summary>
    [JsonPropertyName("payment_collection_method")]
    public string? PaymentCollectionMethod { get; set; }
}
