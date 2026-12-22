using System;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

// Wire-format types for the Maxio (Advanced Billing, formerly Chargify) REST API.
//
// Contract verified against the live Maxio sandbox API and the official SDK documentation
// (maxio-com/ab-dotnet-sdk, developers.maxio.com):
//   GET  /product_families.json                        -> [ { "product_family": { ... } } ]
//   GET  /products.json?product_family_id=&per_page=&page= -> [ { "product": { ... } } ]
//   GET  /customers.json?reference=                    -> { "customer": { ... } }  (404 when unknown)
//   POST /customers.json                               -> { "customer": { ... } }
//   GET  /customers/{id}/subscriptions.json            -> [ { "subscription": { ... } } ]
//   POST /subscriptions.json                           -> { "subscription": { ... } } (201)
//   GET  /site.json                                    -> { "site": { ... } }
//
// Property names are PascalCase; serialization uses JsonNamingPolicy.SnakeCaseLower, so they
// map onto the snake_case wire fields (e.g. PriceInCents -> "price_in_cents").

/// <summary>Envelope for a single customer object.</summary>
public sealed class MaxioCustomerEnvelope
{
    public MaxioCustomerDto? Customer { get; set; }
}

/// <summary>Customer resource.</summary>
public sealed class MaxioCustomerDto
{
    public long Id { get; set; }
    public string? Reference { get; set; }
    public string? Email { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

/// <summary>Request envelope for POST /customers.json.</summary>
public sealed class MaxioCreateCustomerEnvelope
{
    public MaxioNewCustomer? Customer { get; set; }
}

/// <summary>Request body for POST /customers.json.</summary>
public sealed class MaxioNewCustomer
{
    /// <summary>Unique external id for the customer in eShopOnWeb. Maxio enforces uniqueness.</summary>
    public string Reference { get; set; } = string.Empty;

    public string? Email { get; set; }

    /// <summary>Required (non-blank) by Maxio.</summary>
    public string FirstName { get; set; } = string.Empty;

    /// <summary>Required (non-blank) by Maxio.</summary>
    public string LastName { get; set; } = string.Empty;

    public string? Description { get; set; }
}

/// <summary>Envelope for a single product family object.</summary>
public sealed class MaxioProductFamilyEnvelope
{
    public MaxioProductFamilyDto? ProductFamily { get; set; }
}

/// <summary>Product family resource.</summary>
public sealed class MaxioProductFamilyDto
{
    public long Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
}

/// <summary>Envelope for a single product object.</summary>
public sealed class MaxioProductEnvelope
{
    public MaxioProductDto? Product { get; set; }
}

/// <summary>
/// Product resource — a subscribable plan. Nested product_family is included by the API.
/// </summary>
public sealed class MaxioProductDto
{
    public long Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool? RequireCreditCard { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
    public MaxioProductFamilyDto? ProductFamily { get; set; }
}

/// <summary>Envelope for a single subscription object.</summary>
public sealed class MaxioSubscriptionEnvelope
{
    public MaxioSubscriptionDto? Subscription { get; set; }
}

/// <summary>
/// Subscription resource. The API nests the subscribed product (and customer); the fields
/// below are the ones this integration consumes.
/// </summary>
public sealed class MaxioSubscriptionDto
{
    public long Id { get; set; }
    public string? State { get; set; }
    public string? Currency { get; set; }
    public long? ProductPriceInCents { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public bool? CancelAtEndOfPeriod { get; set; }
    public MaxioProductDto? Product { get; set; }
    public MaxioCustomerDto? Customer { get; set; }
}

/// <summary>Request envelope for POST /subscriptions.json.</summary>
public sealed class MaxioCreateSubscriptionEnvelope
{
    public MaxioNewSubscription? Subscription { get; set; }
}

/// <summary>Request body for POST /subscriptions.json.</summary>
public sealed class MaxioNewSubscription
{
    public long? CustomerId { get; set; }
    public string? ProductHandle { get; set; }

    /// <summary>
    /// "remittance" = invoice-based collection, which lets a subscription be created without
    /// a payment method on file (the eShopOnWeb plans are configured without card capture).
    /// Verified against the Maxio sandbox; alternatives per Maxio are "automatic"/"prepaid".
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }
}

/// <summary>Envelope for a single site object.</summary>
public sealed class MaxioSiteEnvelope
{
    public MaxioSiteDto? Site { get; set; }
}

/// <summary>Site resource (used for the site currency).</summary>
public sealed class MaxioSiteDto
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Subdomain { get; set; }
    public string? Currency { get; set; }
}

