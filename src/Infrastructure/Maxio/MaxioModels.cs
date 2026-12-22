using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Wire models for the Maxio (Advanced Billing) REST API.
// Field names are mapped from Maxio's snake_case JSON via a SnakeCaseLower naming policy.
// Shapes below were verified against a live Maxio sandbox site.

/// <summary>A Maxio product family (container for plans and components).</summary>
public class MaxioProductFamily
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
}

/// <summary>A Maxio product. Subscription plans are recurring products in a product family.</summary>
public class MaxioProduct
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public int PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public int? InitialChargeInCents { get; set; }
    public int? TrialPriceInCents { get; set; }
    public string? TrialType { get; set; }
    public bool Taxable { get; set; }
    public bool RequireCreditCard { get; set; }
    public bool RequestCreditCard { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
}

/// <summary>A Maxio customer.</summary>
public class MaxioCustomer
{
    public long Id { get; set; }
    public string? Email { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Organization { get; set; }
    /// <summary>Application-supplied unique identifier; eShopOnWeb uses this to map Maxio customers to site users.</summary>
    public string? Reference { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>A Maxio subscription.</summary>
public class MaxioSubscription
{
    public long Id { get; set; }
    public string? Reference { get; set; }
    /// <summary>Subscription state, e.g. "active", "trialing", "past_due", "canceled".</summary>
    public string? State { get; set; }
    public string? PreviousState { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public int BalanceInCents { get; set; }
    public int ProductPriceInCents { get; set; }
    public string? Currency { get; set; }
    public MaxioProduct? Product { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    /// <summary>Maxio's next assessment (billing) date; the date the next invoice/charge is due.</summary>
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? TrialStartedAt { get; set; }
    public DateTimeOffset? TrialEndedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public bool CancelAtEndOfPeriod { get; set; }
}

/// <summary>Payload for creating a Maxio customer.</summary>
public class MaxioCreateCustomerRequest
{
    public string Email { get; set; } = string.Empty;
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Organization { get; set; }
    /// <summary>Must be unique per site; used for idempotent customer lookup.</summary>
    public string? Reference { get; set; }
}

/// <summary>Payload for creating a Maxio subscription.</summary>
public class MaxioCreateSubscriptionRequest
{
    /// <summary>Existing customer id. Mutually exclusive with <see cref="CustomerReference"/>.</summary>
    public long? CustomerId { get; set; }
    /// <summary>Existing customer reference. Mutually exclusive with <see cref="CustomerId"/>.</summary>
    public string? CustomerReference { get; set; }
    /// <summary>Plan to subscribe to, by handle or id.</summary>
    public string? ProductHandle { get; set; }
    public long? ProductId { get; set; }
    /// <summary>
    /// "automatic" (charge a card on file) or "remittance" (invoice the customer, no card required).
    /// This flow does not capture payment details, so it uses "remittance".
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }
    /// <summary>Must be unique per site; used for idempotent subscription lookup.</summary>
    public string? Reference { get; set; }
}

// --- Response envelope types ---
// Verified wire shapes:
//   GET /product_families.json                 -> [ {"product_family": {...}}, ... ]
//   GET /product_families/{id}/products.json   -> [ {"product": {...}}, ... ]
//   GET /customers.json?reference={reference}  -> { "customer": {...} }  (404 when not found)
//   POST /customers.json                       -> { "customer": {...} }  (201)
//   GET /subscriptions.json?reference={ref}    -> [ {"subscription": {...}}, ... ]
//   GET /customers/{id}/subscriptions.json     -> [ {"subscription": {...}}, ... ]
//   POST /subscriptions.json                   -> { "subscription": {...} }  (201)

internal class MaxioProductFamilyWrapper
{
    public MaxioProductFamily ProductFamily { get; set; } = new();
}

internal class MaxioProductWrapper
{
    public MaxioProduct Product { get; set; } = new();
}

internal class MaxioCustomerResponse
{
    public MaxioCustomer Customer { get; set; } = new();
}

internal class MaxioSubscriptionWrapper
{
    public MaxioSubscription Subscription { get; set; } = new();
}

internal class MaxioSubscriptionResponse
{
    public MaxioSubscription Subscription { get; set; } = new();
}