using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Maxio;

//
// Contract models for the subset of the Maxio Advanced Billing OpenAPI specification
// (maxio-spec/maxio/openapi.yaml) that the eShopOnWeb subscription billing capability uses.
// Property names are PascalCase; the client serializes them with a snake_case naming policy,
// matching the wire format defined by the specification.
//

/// <summary>A Maxio customer (Customer schema).</summary>
public class MaxioCustomer
{
    public long Id { get; set; }
    public string? Reference { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? Organization { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>Response wrapper: { "customer": { ... } }.</summary>
public class MaxioCustomerResponse
{
    public MaxioCustomer? Customer { get; set; }
}

/// <summary>Nested product family reference (Product-Family summary as returned inside a product).</summary>
public class MaxioProductFamilySummary
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
}

/// <summary>A Maxio product (Product schema) — used as a subscription plan.</summary>
public class MaxioProduct
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public long? InitialChargeInCents { get; set; }
    public long? TrialPriceInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public bool Taxable { get; set; }
    public bool RequireCreditCard { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
    public int VersionNumber { get; set; }
    public MaxioProductFamilySummary? ProductFamily { get; set; }
}

/// <summary>Response wrapper: { "product": { ... } }.</summary>
public class MaxioProductResponse
{
    public MaxioProduct? Product { get; set; }
}

/// <summary>A Maxio subscription (Subscription schema).</summary>
public class MaxioSubscription
{
    public long Id { get; set; }
    public string State { get; set; } = string.Empty;
    public string? Reference { get; set; }
    public long BalanceInCents { get; set; }
    public long ProductPriceInCents { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? TrialStartedAt { get; set; }
    public DateTimeOffset? TrialEndedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public bool? CancelAtEndOfPeriod { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public MaxioCustomer? Customer { get; set; }
    public MaxioProduct? Product { get; set; }
}

/// <summary>Response wrapper: { "subscription": { ... } }.</summary>
public class MaxioSubscriptionResponse
{
    public MaxioSubscription? Subscription { get; set; }
}

/// <summary>Request body for POST /customers.json.</summary>
public class MaxioCreateCustomerRequest
{
    public MaxioCreateCustomer Customer { get; set; } = new();
}

/// <summary>The customer payload of POST /customers.json (Create-Customer schema).</summary>
public class MaxioCreateCustomer
{
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string? Organization { get; set; }
    public string? Reference { get; set; }
}

/// <summary>Request body for POST /subscriptions.json.</summary>
public class MaxioCreateSubscriptionRequest
{
    public MaxioCreateSubscription Subscription { get; set; } = new();
}

/// <summary>
/// The subscription payload of POST /subscriptions.json (Create-Subscription schema).
/// Only the fields eShopOnWeb needs are modeled.
/// </summary>
public class MaxioCreateSubscription
{
    public string? ProductHandle { get; set; }
    public long? CustomerId { get; set; }
    public string? CustomerReference { get; set; }
    public string? PaymentCollectionMethod { get; set; }
}

/// <summary>
/// Terminal subscription states, per the Subscription-State schema in the specification.
/// Subscriptions in these states do not count as an existing enrollment, so a shopper
/// may subscribe again.
/// </summary>
public static class MaxioSubscriptionStates
{
    public static readonly IReadOnlySet<string> Terminal = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    public static bool IsTerminal(string? state) => state is not null && Terminal.Contains(state);
}