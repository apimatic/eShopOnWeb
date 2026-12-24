using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// ---- API payloads (snake_case on the wire, mapped by JsonSerializerOptions) ----

public sealed class MaxioSite
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Subdomain { get; set; }
    public string? Currency { get; set; }
    public bool RelationshipInvoicingEnabled { get; set; }
}

public sealed class MaxioSiteEnvelope
{
    public MaxioSite? Site { get; set; }
}

public sealed class MaxioProductFamily
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
}

public sealed class MaxioProduct
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool RequireCreditCard { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
    public MaxioProductFamily? ProductFamily { get; set; }
}

public sealed class MaxioProductEnvelope
{
    public MaxioProduct? Product { get; set; }
}

public sealed class MaxioProductListEnvelope
{
    public List<MaxioProductEnvelope> Items { get; set; } = new List<MaxioProductEnvelope>();
}

public sealed class MaxioCustomer
{
    public long Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? Reference { get; set; }
}

public sealed class MaxioCustomerEnvelope
{
    public MaxioCustomer? Customer { get; set; }
}

public sealed class MaxioSubscription
{
    public long Id { get; set; }
    public string? State { get; set; }
    public string? Reference { get; set; }
    public string? Currency { get; set; }
    public long ProductPriceInCents { get; set; }
    public long BalanceInCents { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public bool? CancelAtEndOfPeriod { get; set; }
    public MaxioCustomer? Customer { get; set; }
    public MaxioProduct? Product { get; set; }
}

public sealed class MaxioSubscriptionEnvelope
{
    public MaxioSubscription? Subscription { get; set; }
}

public sealed class MaxioSubscriptionListEnvelope
{
    public List<MaxioSubscriptionEnvelope> Items { get; set; } = new List<MaxioSubscriptionEnvelope>();
}

public sealed class MaxioCustomerInput
{
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
}

public sealed class MaxioSubscriptionInput
{
    public string ProductHandle { get; set; } = string.Empty;
    public long CustomerId { get; set; }
    public string Reference { get; set; } = string.Empty;
    public string PaymentCollectionMethod { get; set; } = string.Empty;
}

// ---- Domain-facing models exposed to the API layer ----

public sealed record BillingCustomerInfo(string UserId, string Email, string FirstName, string LastName);

public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string Description,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod,
    bool IsDefault);

public sealed record CustomerSubscription(
    long Id,
    string Reference,
    string State,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod);

public sealed record SubscribeResult(CustomerSubscription Subscription, bool AlreadySubscribed);