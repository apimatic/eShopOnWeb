using System;

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// DTOs mirroring the Maxio Advanced Billing OpenAPI specification
// (maxio-spec/maxio/openapi.yaml). Only the fields this integration consumes are
// mapped; unknown fields in the payload are ignored.

/// <summary>
/// Payment collection method values (spec: components/schemas/Collection-Method.yaml).
/// </summary>
public static class MaxioCollectionMethods
{
    /// <summary>Charge a payment method on file automatically at each renewal.</summary>
    public const string Automatic = "automatic";

    /// <summary>Issue an invoice; the customer pays it by remittance (no card required).</summary>
    public const string Remittance = "remittance";

    /// <summary>Draw down a prepaid balance.</summary>
    public const string Prepaid = "prepaid";
}

/// <summary>Wrapper for a single customer payload: <c>{ "customer": { ... } }</c>.</summary>
public sealed class MaxioCustomerResponse
{
    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }
}

/// <summary>Customer object (spec: components/schemas/Customer-Response.yaml → Customer).</summary>
public sealed class MaxioCustomer
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("first_name")]
    public string? FirstName { get; set; }

    [JsonPropertyName("last_name")]
    public string? LastName { get; set; }

    [JsonPropertyName("email")]
    public string? Email { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }
}

/// <summary>Wrapper for a single product payload: <c>{ "product": { ... } }</c>.</summary>
public sealed class MaxioProductResponse
{
    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; set; }
}

/// <summary>Product object (spec: components/schemas/Product-Response.yaml → Product). In the Maxio catalog a subscribable plan is a product.</summary>
public sealed class MaxioProduct
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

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

    [JsonPropertyName("taxable")]
    public bool Taxable { get; set; }

    [JsonPropertyName("archived_at")]
    [JsonConverter(typeof(MaxioNullableDateTimeConverter))]
    public DateTime? ArchivedAt { get; set; }

    [JsonPropertyName("product_family")]
    public MaxioProductFamily? ProductFamily { get; set; }
}

/// <summary>Product family object (spec: components/schemas/Product-Family.yaml).</summary>
public sealed class MaxioProductFamily
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }
}

/// <summary>Wrapper for a single subscription payload: <c>{ "subscription": { ... } }</c>.</summary>
public sealed class MaxioSubscriptionResponse
{
    [JsonPropertyName("subscription")]
    public MaxioSubscription? Subscription { get; set; }
}

/// <summary>Subscription object (spec: components/schemas/Subscription-Response.yaml → Subscription).</summary>
public sealed class MaxioSubscription
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("product_price_in_cents")]
    public int ProductPriceInCents { get; set; }

    [JsonPropertyName("created_at")]
    [JsonConverter(typeof(MaxioNullableDateTimeConverter))]
    public DateTime? CreatedAt { get; set; }

    [JsonPropertyName("activated_at")]
    [JsonConverter(typeof(MaxioNullableDateTimeConverter))]
    public DateTime? ActivatedAt { get; set; }

    [JsonPropertyName("current_period_started_at")]
    [JsonConverter(typeof(MaxioNullableDateTimeConverter))]
    public DateTime? CurrentPeriodStartedAt { get; set; }

    /// <summary>
    /// End of the current recurring period — i.e. when the next regularly scheduled
    /// charge will occur (spec: Subscription.yaml → current_period_ends_at).
    /// </summary>
    [JsonPropertyName("current_period_ends_at")]
    [JsonConverter(typeof(MaxioNullableDateTimeConverter))]
    public DateTime? CurrentPeriodEndsAt { get; set; }

    [JsonPropertyName("expires_at")]
    [JsonConverter(typeof(MaxioNullableDateTimeConverter))]
    public DateTime? ExpiresAt { get; set; }

    [JsonPropertyName("canceled_at")]
    [JsonConverter(typeof(MaxioNullableDateTimeConverter))]
    public DateTime? CanceledAt { get; set; }

    /// <summary>
    /// The subscribed product (plan). Null for subscriptions built purely from
    /// components in sites with the new catalog experience.
    /// </summary>
    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; set; }

    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }
}

/// <summary>Request body wrapper for creating a customer (spec: components/schemas/Create-Customer-Request.yaml).</summary>
public sealed class MaxioCreateCustomerRequest
{
    [JsonPropertyName("customer")]
    public MaxioCreateCustomer Body { get; set; } = new();
}

/// <summary>Create-customer payload (spec: components/schemas/Create-Customer.yaml). first_name, last_name and email are required.</summary>
public sealed class MaxioCreateCustomer
{
    [JsonPropertyName("first_name")]
    public string FirstName { get; set; } = string.Empty;

    [JsonPropertyName("last_name")]
    public string LastName { get; set; } = string.Empty;

    [JsonPropertyName("email")]
    public string Email { get; set; } = string.Empty;

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }
}

/// <summary>Request body wrapper for creating a subscription (spec: components/schemas/Create-Subscription-Request.yaml).</summary>
public sealed class MaxioCreateSubscriptionRequest
{
    [JsonPropertyName("subscription")]
    public MaxioCreateSubscription Body { get; set; } = new();
}

/// <summary>
/// Create-subscription payload (spec: components/schemas/Create-Subscription.yaml).
/// A plan is identified by <c>product_handle</c>; an existing customer by
/// <c>customer_id</c>. No payment information is sent: the eShopOnWeb subscribe flow
/// never collects card or bank details.
/// </summary>
public sealed class MaxioCreateSubscription
{
    [JsonPropertyName("product_handle")]
    public string ProductHandle { get; set; } = string.Empty;

    [JsonPropertyName("customer_id")]
    public long CustomerId { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    /// <summary>
    /// Payment collection method (spec: components/schemas/Collection-Method.yaml —
    /// <c>automatic</c>, <c>remittance</c>, <c>prepaid</c>).
    /// </summary>
    [JsonPropertyName("payment_collection_method")]
    public string? PaymentCollectionMethod { get; set; }
}