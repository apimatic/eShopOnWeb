using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// A Maxio product (a subscribable "plan") as returned by the
/// <c>GET /product_families/{product_family_id}/products.json</c> endpoint.
/// Property names mirror the Maxio OpenAPI specification exactly.
/// </summary>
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
    public long? PriceInCents { get; set; }

    [JsonPropertyName("interval")]
    public int? Interval { get; set; }

    [JsonPropertyName("interval_unit")]
    public string? IntervalUnit { get; set; }

    [JsonPropertyName("initial_charge_in_cents")]
    public long? InitialChargeInCents { get; set; }

    [JsonPropertyName("trial_price_in_cents")]
    public long? TrialPriceInCents { get; set; }

    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; set; }

    [JsonPropertyName("require_credit_card")]
    public bool RequireCreditCard { get; set; }

    [JsonPropertyName("taxable")]
    public bool Taxable { get; set; }

    [JsonPropertyName("product_family")]
    public MaxioProductFamily? ProductFamily { get; set; }
}

/// <summary>
/// The product family a <see cref="MaxioProduct"/> belongs to
/// (nested "product_family" object in the Maxio API).
/// </summary>
public sealed class MaxioProductFamily
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }
}

/// <summary>
/// A Maxio customer, as returned by the customer endpoints of the
/// Maxio OpenAPI specification.
/// </summary>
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

    /// <summary>
    /// The unique application-side identifier of the customer. eShopOnWeb uses the
    /// authenticated user's name (their unique account identifier) as the reference.
    /// </summary>
    [JsonPropertyName("reference")]
    public string? Reference { get; set; }
}

/// <summary>
/// A Maxio subscription, as returned by the subscription endpoints of the
/// Maxio OpenAPI specification.
/// </summary>
public sealed class MaxioSubscription
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    /// <summary>
    /// One of the subscription states defined by the Maxio OpenAPI specification
    /// (active, trialing, past_due, canceled, ...).
    /// </summary>
    [JsonPropertyName("state")]
    public string? State { get; set; }

    /// <summary>
    /// The recurring amount of the subscribed product, in cents.
    /// </summary>
    [JsonPropertyName("product_price_in_cents")]
    public long? ProductPriceInCents { get; set; }

    /// <summary>
    /// End of the current recurring period — i.e. when the next regularly scheduled
    /// charge attempt occurs (the Maxio OpenAPI specification's description of this
    /// field). Surfaced to callers as the subscription's next billing date.
    /// </summary>
    [JsonPropertyName("current_period_ends_at")]
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    [JsonPropertyName("current_period_started_at")]
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("activated_at")]
    public DateTimeOffset? ActivatedAt { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("canceled_at")]
    public DateTimeOffset? CanceledAt { get; set; }

    [JsonPropertyName("payment_collection_method")]
    public string? PaymentCollectionMethod { get; set; }

    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; set; }

    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }
}

/// <summary>
/// Payload for <c>POST /customers.json</c> (the "customer" object of the
/// Create-Customer-Request schema in the Maxio OpenAPI specification).
/// first_name, last_name and email are required by the specification;
/// reference is the unique application-side identifier.
/// </summary>
public sealed class NewMaxioCustomer
{
    [JsonPropertyName("first_name")]
    public string FirstName { get; set; } = string.Empty;

    [JsonPropertyName("last_name")]
    public string LastName { get; set; } = string.Empty;

    [JsonPropertyName("email")]
    public string Email { get; set; } = string.Empty;

    [JsonPropertyName("reference")]
    public string Reference { get; set; } = string.Empty;
}

/// <summary>
/// Payload for <c>POST /subscriptions.json</c> (the "subscription" object of the
/// Create-Subscription-Request schema in the Maxio OpenAPI specification).
/// The client adds the payment collection method on send.
/// </summary>
public sealed class NewMaxioSubscription
{
    public NewMaxioSubscription(long customerId, string productHandle)
    {
        CustomerId = customerId;
        ProductHandle = productHandle;
    }

    [JsonPropertyName("customer_id")]
    public long CustomerId { get; set; }

    [JsonPropertyName("product_handle")]
    public string ProductHandle { get; set; }

    [JsonPropertyName("payment_collection_method")]
    public string? PaymentCollectionMethod { get; set; }
}