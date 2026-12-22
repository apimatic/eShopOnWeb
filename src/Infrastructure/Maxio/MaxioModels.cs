using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Wire models for the Maxio Advanced Billing REST API.
// Field names and shapes follow the official Maxio API reference and were verified
// against a live sandbox site. Only the fields this integration consumes are mapped;
// unknown fields in Maxio responses are ignored on deserialization.

/// <summary>A Maxio customer (the billing identity of an eShopOnWeb user).</summary>
public class MaxioCustomer
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("email")]
    public string? Email { get; set; }

    [JsonPropertyName("first_name")]
    public string? FirstName { get; set; }

    [JsonPropertyName("last_name")]
    public string? LastName { get; set; }

    [JsonPropertyName("organization")]
    public string? Organization { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }
}

/// <summary>A Maxio product family — the container of the subscribable plans.</summary>
public class MaxioProductFamily
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; set; }
}

/// <summary>
/// A Maxio product — a subscribable plan inside a product family (Maxio's new catalog
/// terminology: "plans" are products with price points).
/// </summary>
public class MaxioProduct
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
    public long PriceInCents { get; set; }

    [JsonPropertyName("interval")]
    public int Interval { get; set; }

    [JsonPropertyName("interval_unit")]
    public string? IntervalUnit { get; set; }

    [JsonPropertyName("taxable")]
    public bool Taxable { get; set; }

    [JsonPropertyName("require_credit_card")]
    public bool RequireCreditCard { get; set; }

    [JsonPropertyName("request_credit_card")]
    public bool RequestCreditCard { get; set; }

    [JsonPropertyName("trial_price_in_cents")]
    public long? TrialPriceInCents { get; set; }

    [JsonPropertyName("trial_interval")]
    public int? TrialInterval { get; set; }

    [JsonPropertyName("initial_charge_in_cents")]
    public long? InitialChargeInCents { get; set; }

    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; set; }

    [JsonPropertyName("product_family")]
    public MaxioProductFamily? ProductFamily { get; set; }
}

/// <summary>
/// A Maxio component — a billable add-on (metered, quantity-based or on/off) that can be
/// attached to a subscription.
/// </summary>
public class MaxioComponent
{
    /// <summary>Component kind, e.g. "metered_component", "quantity_based_component", "on_off_component".</summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }

    [JsonPropertyName("pricing_scheme")]
    public string? PricingScheme { get; set; }

    [JsonPropertyName("unit_name")]
    public string? UnitName { get; set; }

    /// <summary>Unit price as a decimal string, e.g. "0.01".</summary>
    [JsonPropertyName("unit_price")]
    public string? UnitPrice { get; set; }

    [JsonPropertyName("taxable")]
    public bool Taxable { get; set; }

    [JsonPropertyName("archived")]
    public bool Archived { get; set; }

    [JsonPropertyName("product_family_id")]
    public long? ProductFamilyId { get; set; }
}

/// <summary>The plan (product) portion of a Maxio subscription, as embedded in subscription responses.</summary>
public class MaxioSubscriptionProduct
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }

    [JsonPropertyName("price_in_cents")]
    public long? PriceInCents { get; set; }

    [JsonPropertyName("interval")]
    public int? Interval { get; set; }

    [JsonPropertyName("interval_unit")]
    public string? IntervalUnit { get; set; }
}

/// <summary>A Maxio subscription — a customer's enrollment in a plan.</summary>
public class MaxioSubscription
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    /// <summary>Subscription state, e.g. "active", "canceled", "past_due", "trialing".</summary>
    [JsonPropertyName("state")]
    public string? State { get; set; }

    /// <summary>The application-supplied unique reference of the subscription.</summary>
    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("balance_in_cents")]
    public long? BalanceInCents { get; set; }

    [JsonPropertyName("product_price_in_cents")]
    public long? ProductPriceInCents { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("payment_collection_method")]
    public string? PaymentCollectionMethod { get; set; }

    [JsonPropertyName("current_period_started_at")]
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    [JsonPropertyName("current_period_ends_at")]
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    /// <summary>The date of the next assessment (i.e. the next billing date).</summary>
    [JsonPropertyName("next_assessment_at")]
    public DateTimeOffset? NextAssessmentAt { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("activated_at")]
    public DateTimeOffset? ActivatedAt { get; set; }

    [JsonPropertyName("canceled_at")]
    public DateTimeOffset? CanceledAt { get; set; }

    [JsonPropertyName("cancel_at_end_of_period")]
    public bool? CancelAtEndOfPeriod { get; set; }

    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }

    /// <summary>
    /// The subscribed plan. Null on sites using the new catalog experience with
    /// component-only subscriptions.
    /// </summary>
    [JsonPropertyName("product")]
    public MaxioSubscriptionProduct? Product { get; set; }
}

/// <summary>Input for creating (or ensuring) a Maxio customer.</summary>
public class MaxioCustomerDraft
{
    /// <summary>Unique application-side reference; Maxio rejects duplicates, which makes customer creation idempotent.</summary>
    public required string Reference { get; init; }

    public string? Email { get; init; }

    public required string FirstName { get; init; }

    public required string LastName { get; init; }

    public string? Organization { get; init; }
}

/// <summary>Input for creating a Maxio subscription.</summary>
public class MaxioSubscriptionDraft
{
    public required string ProductHandle { get; init; }

    public required long CustomerId { get; init; }

    /// <summary>Unique application-side reference; Maxio rejects duplicates, which makes subscription creation idempotent.</summary>
    public required string Reference { get; init; }

    /// <summary>
    /// Payment collection method. Defaults to "remittance" (invoice billing): the seeded
    /// plans do not require a card on file, so no payment capture happens at signup.
    /// </summary>
    public string PaymentCollectionMethod { get; init; } = "remittance";

    public IReadOnlyList<MaxioComponentAllocation>? Components { get; init; }
}

/// <summary>A component allocation on a new subscription.</summary>
public class MaxioComponentAllocation
{
    public required long ComponentId { get; init; }

    /// <summary>Initial balance for metered components.</summary>
    public decimal? UnitBalance { get; init; }

    /// <summary>Allocated quantity for quantity-based components.</summary>
    public decimal? AllocatedQuantity { get; init; }

    /// <summary>Enabled flag for on/off components.</summary>
    public bool? Enabled { get; init; }
}

// --- Response envelopes and create payloads (Maxio-specific JSON shapes) ---

internal class MaxioCustomerEnvelope
{
    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }
}

internal class MaxioSubscriptionEnvelope
{
    [JsonPropertyName("subscription")]
    public MaxioSubscription? Subscription { get; set; }
}

internal class MaxioProductListEntry
{
    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; set; }
}

internal class MaxioComponentListEntry
{
    [JsonPropertyName("component")]
    public MaxioComponent? Component { get; set; }
}

internal class MaxioSubscriptionListEntry
{
    [JsonPropertyName("subscription")]
    public MaxioSubscription? Subscription { get; set; }
}

internal class MaxioCustomerCreateRequest
{
    [JsonPropertyName("customer")]
    public MaxioCustomerCreate Customer { get; set; } = new();

    [JsonPropertyName("uniqueness_token")]
    public string UniquenessToken { get; set; } = string.Empty;
}

internal class MaxioCustomerCreate
{
    [JsonPropertyName("reference")]
    public string Reference { get; set; } = string.Empty;

    [JsonPropertyName("email")]
    public string? Email { get; set; }

    [JsonPropertyName("first_name")]
    public string FirstName { get; set; } = string.Empty;

    [JsonPropertyName("last_name")]
    public string LastName { get; set; } = string.Empty;

    [JsonPropertyName("organization")]
    public string? Organization { get; set; }
}

internal class MaxioSubscriptionCreateRequest
{
    [JsonPropertyName("subscription")]
    public MaxioSubscriptionCreate Subscription { get; set; } = new();

    [JsonPropertyName("uniqueness_token")]
    public string UniquenessToken { get; set; } = string.Empty;
}

internal class MaxioSubscriptionCreate
{
    [JsonPropertyName("product_handle")]
    public string ProductHandle { get; set; } = string.Empty;

    [JsonPropertyName("customer_id")]
    public long CustomerId { get; set; }

    [JsonPropertyName("reference")]
    public string Reference { get; set; } = string.Empty;

    [JsonPropertyName("payment_collection_method")]
    public string PaymentCollectionMethod { get; set; } = "remittance";

    [JsonPropertyName("components")]
    public List<MaxioSubscriptionComponentCreate>? Components { get; set; }
}

internal class MaxioSubscriptionComponentCreate
{
    [JsonPropertyName("component_id")]
    public long ComponentId { get; set; }

    [JsonPropertyName("unit_balance")]
    public decimal? UnitBalance { get; set; }

    [JsonPropertyName("allocated_quantity")]
    public decimal? AllocatedQuantity { get; set; }

    [JsonPropertyName("enabled")]
    public bool? Enabled { get; set; }
}