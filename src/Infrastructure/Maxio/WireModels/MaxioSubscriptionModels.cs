using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Maxio.WireModels;

// Shapes mirror maxio-spec/maxio/components/schemas/Create-Subscription-Request.yaml,
// Create-Subscription.yaml, Subscription-Response.yaml and Subscription.yaml.

public sealed class CreateSubscriptionRequest
{
    [JsonPropertyName("subscription")]
    public CreateSubscriptionBody Subscription { get; set; } = new();
}

public sealed class CreateSubscriptionBody
{
    [JsonPropertyName("product_handle")]
    public string ProductHandle { get; set; } = string.Empty;

    [JsonPropertyName("customer_id")]
    public int CustomerId { get; set; }

    /// <summary>Collection-Method.yaml enum value. Remittance enrolls without
    /// charging or requiring a payment profile (see the spec's Basic example).</summary>
    [JsonPropertyName("payment_collection_method")]
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Application-supplied key used for idempotent enrollment.</summary>
    [JsonPropertyName("reference")]
    public string Reference { get; set; } = string.Empty;
}

public sealed class SubscriptionResponse
{
    [JsonPropertyName("subscription")]
    public Subscription? Subscription { get; set; }
}

public sealed class Subscription
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("product_price_in_cents")]
    public long ProductPriceInCents { get; set; }

    /// <summary>The spec's read-side field for the next billing date
    /// (next_billing_at is input-only and never returned).</summary>
    [JsonPropertyName("current_period_ends_at")]
    public string? CurrentPeriodEndsAt { get; set; }

    [JsonPropertyName("next_assessment_at")]
    public string? NextAssessmentAt { get; set; }

    [JsonPropertyName("created_at")]
    public string? CreatedAt { get; set; }

    [JsonPropertyName("customer")]
    public Customer? Customer { get; set; }

    [JsonPropertyName("product")]
    public Product? Product { get; set; }
}
