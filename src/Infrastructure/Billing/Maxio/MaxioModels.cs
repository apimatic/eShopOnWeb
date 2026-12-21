using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// Models for the Maxio Advanced Billing API, mapped strictly from the Maxio OpenAPI
// specification (maxio-spec/maxio/openapi.yaml): Product, Customer and Subscription
// schemas plus their response envelopes ({ "product": {...} }, { "customer": {...} },
// { "subscription": {...} }). Field names are snake_case on the wire, per the spec.

/// <summary>Product family reference nested in a product (Product-Family schema).</summary>
public class MaxioProductFamily
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }
}

/// <summary>A Maxio product (a subscribable plan), per the Product schema.</summary>
public class MaxioProduct
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("price_in_cents")]
    public int PriceInCents { get; set; }

    [JsonPropertyName("interval")]
    public int Interval { get; set; }

    [JsonPropertyName("interval_unit")]
    public string? IntervalUnit { get; set; }

    [JsonPropertyName("trial_price_in_cents")]
    public int? TrialPriceInCents { get; set; }

    [JsonPropertyName("trial_interval")]
    public int? TrialInterval { get; set; }

    [JsonPropertyName("trial_interval_unit")]
    public string? TrialIntervalUnit { get; set; }

    [JsonPropertyName("initial_charge_in_cents")]
    public int? InitialChargeInCents { get; set; }

    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; set; }

    [JsonPropertyName("require_credit_card")]
    public bool RequireCreditCard { get; set; }

    [JsonPropertyName("taxable")]
    public bool Taxable { get; set; }

    [JsonPropertyName("product_family")]
    public MaxioProductFamily? ProductFamily { get; set; }
}

/// <summary>Envelope for a single product (Product-Response schema).</summary>
public class MaxioProductResponse
{
    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; set; }
}

/// <summary>A Maxio customer, per the Customer schema (subset of fields used here).</summary>
public class MaxioCustomer
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("first_name")]
    public string? FirstName { get; set; }

    [JsonPropertyName("last_name")]
    public string? LastName { get; set; }

    [JsonPropertyName("email")]
    public string? Email { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>Envelope for a single customer (Customer-Response schema).</summary>
public class MaxioCustomerResponse
{
    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }
}

/// <summary>A Maxio subscription, per the Subscription schema (subset of fields used here).</summary>
public class MaxioSubscription
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    /// <summary>The app-provided reference value, used for idempotent lookups.</summary>
    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    /// <summary>
    /// One of the Subscription-State enum values (active, trialing, past_due,
    /// canceled, ...). Kept as a string so unexpected states never break deserialization.
    /// </summary>
    [JsonPropertyName("state")]
    public string? State { get; set; }

    /// <summary>The subscription's own price in cents (Subscription.product_price_in_cents).</summary>
    [JsonPropertyName("product_price_in_cents")]
    public int? ProductPriceInCents { get; set; }

    [JsonPropertyName("current_period_started_at")]
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    /// <summary>
    /// The date the next billing cycle/assessment occurs. The spec's Subscription schema
    /// has no "next_billing_at" response field; current_period_ends_at is the
    /// next-billing-date equivalent (per its schema description and next_assessment_at
    /// tracking it).
    /// </summary>
    [JsonPropertyName("current_period_ends_at")]
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    [JsonPropertyName("next_assessment_at")]
    public DateTimeOffset? NextAssessmentAt { get; set; }

    [JsonPropertyName("activated_at")]
    public DateTimeOffset? ActivatedAt { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; set; }

    [JsonPropertyName("canceled_at")]
    public DateTimeOffset? CanceledAt { get; set; }

    [JsonPropertyName("expires_at")]
    public DateTimeOffset? ExpiresAt { get; set; }

    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }

    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; set; }
}

/// <summary>Envelope for a single subscription (Subscription-Response schema).</summary>
public class MaxioSubscriptionResponse
{
    [JsonPropertyName("subscription")]
    public MaxioSubscription? Subscription { get; set; }
}

/// <summary>Request body for POST /customers.json (Create-Customer-Request schema).</summary>
public class MaxioCreateCustomerRequest
{
    [JsonPropertyName("customer")]
    public MaxioCustomerCreate Payload { get; set; } = new();
}

/// <summary>The customer payload of <see cref="MaxioCreateCustomerRequest"/> (Create-Customer schema).</summary>
public class MaxioCustomerCreate
{
    [JsonPropertyName("first_name")]
    public string FirstName { get; set; } = string.Empty;

    [JsonPropertyName("last_name")]
    public string LastName { get; set; } = string.Empty;

    [JsonPropertyName("email")]
    public string Email { get; set; } = string.Empty;

    /// <summary>App-provided unique identifier; Maxio enforces one customer per reference.</summary>
    [JsonPropertyName("reference")]
    public string? Reference { get; set; }
}

/// <summary>Request body for POST /subscriptions.json (Create-Subscription-Request schema).</summary>
public class MaxioCreateSubscriptionRequest
{
    [JsonPropertyName("subscription")]
    public MaxioSubscriptionCreate Payload { get; set; } = new();
}

/// <summary>The subscription payload of <see cref="MaxioCreateSubscriptionRequest"/> (Create-Subscription schema).</summary>
public class MaxioSubscriptionCreate
{
    /// <summary>The API handle of the product (plan) to subscribe to.</summary>
    [JsonPropertyName("product_handle")]
    public string? ProductHandle { get; set; }

    /// <summary>Reference of an existing customer; identifies the subscriber.</summary>
    [JsonPropertyName("customer_reference")]
    public string? CustomerReference { get; set; }

    /// <summary>App-provided reference for the subscription itself; used for idempotent lookups.</summary>
    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    /// <summary>
    /// Optional card details created alongside the subscription (Create-Subscription
    /// schema: "credit_card_attributes" — interchangeable with payment_profile_attributes).
    /// </summary>
    [JsonPropertyName("credit_card_attributes")]
    public MaxioCreditCardAttributes? CreditCardAttributes { get; set; }
}

/// <summary>
/// Card details for subscription signup, per the spec's Payment-Profile-Attributes
/// schema (aliased as "credit_card_attributes" on Create-Subscription).
/// </summary>
public class MaxioCreditCardAttributes
{
    /// <summary>The full credit card number (schema: "The full credit card number (string representation...)").</summary>
    [JsonPropertyName("full_number")]
    public string FullNumber { get; set; } = string.Empty;

    /// <summary>Expiration month (1-12).</summary>
    [JsonPropertyName("expiration_month")]
    public int ExpirationMonth { get; set; }

    /// <summary>4-digit expiration year.</summary>
    [JsonPropertyName("expiration_year")]
    public int ExpirationYear { get; set; }
}