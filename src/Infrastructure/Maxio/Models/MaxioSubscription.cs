using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Maxio.Models;

/// <summary>
/// Wire shape of a Maxio subscription (spec: components/schemas/Subscription.yaml).
/// Doubles as the create-subscription request body: the request selects the plan
/// with <see cref="ProductHandle"/> and the customer with <see cref="CustomerId"/>
/// (or <see cref="CustomerReference"/>), while responses nest <see cref="Product"/>
/// and <see cref="Customer"/> objects instead. Null properties are omitted on write.
/// </summary>
public class MaxioSubscription
{
    /// <summary>System-assigned id. Nullable so it is omitted from create requests.</summary>
    [JsonPropertyName("id")]
    public long? Id { get; set; }

    /// <summary>Subscription state (spec: components/schemas/Subscription-State.yaml).</summary>
    [JsonPropertyName("state")]
    public string? State { get; set; }

    /// <summary>Application-side reference for the subscription, used to make enrollment idempotent.</summary>
    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    /// <summary>Nullable so it is omitted from create requests.</summary>
    [JsonPropertyName("balance_in_cents")]
    public long? BalanceInCents { get; set; }

    [JsonPropertyName("product_price_in_cents")]
    public long? ProductPriceInCents { get; set; }

    [JsonPropertyName("current_period_started_at")]
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    /// <summary>When the next regularly scheduled assessment (billing attempt) occurs.</summary>
    [JsonPropertyName("current_period_ends_at")]
    public DateTimeOffset? CurrentPeriodEndedAt { get; set; }

    [JsonPropertyName("next_assessment_at")]
    public DateTimeOffset? NextAssessmentAt { get; set; }

    [JsonPropertyName("trial_started_at")]
    public DateTimeOffset? TrialStartedAt { get; set; }

    [JsonPropertyName("trial_ended_at")]
    public DateTimeOffset? TrialEndedAt { get; set; }

    [JsonPropertyName("activated_at")]
    public DateTimeOffset? ActivatedAt { get; set; }

    [JsonPropertyName("expires_at")]
    public DateTimeOffset? ExpiresAt { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("canceled_at")]
    public DateTimeOffset? CanceledAt { get; set; }

    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }

    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; set; }

    /// <summary>How the subscription's balance is collected (spec: Collection-Method).</summary>
    [JsonPropertyName("payment_collection_method")]
    public string? PaymentCollectionMethod { get; set; }

    // --- Create-subscription request fields (spec: components/schemas/Create-Subscription.yaml) ---

    /// <summary>Request: API handle of the product (plan) to subscribe to.</summary>
    [JsonPropertyName("product_handle")]
    public string? ProductHandle { get; set; }

    /// <summary>Request: id of an existing customer. Required unless customer_reference or customer_attributes is given.</summary>
    [JsonPropertyName("customer_id")]
    public long? CustomerId { get; set; }

    /// <summary>Request: reference of an existing customer.</summary>
    [JsonPropertyName("customer_reference")]
    public string? CustomerReference { get; set; }
}