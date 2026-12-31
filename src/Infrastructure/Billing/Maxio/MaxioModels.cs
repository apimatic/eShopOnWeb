using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of the Maxio Advanced Billing OpenAPI schemas this integration uses. Property names map to
// the spec's snake_case names through MaxioClient's serializer options.

internal record SiteResponse(MaxioSite Site);

internal record MaxioSite
{
    public string? Currency { get; init; }
    public bool? RelationshipInvoicingEnabled { get; init; }
}

internal record ProductResponse(MaxioProduct Product);

internal record MaxioProduct
{
    public long Id { get; init; }
    public string? Name { get; init; }
    public string? Handle { get; init; }
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public int Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public long? InitialChargeInCents { get; init; }
    public long? TrialPriceInCents { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public bool RequireCreditCard { get; init; }
    public DateTimeOffset? ArchivedAt { get; init; }
}

internal record CustomerResponse(MaxioCustomer Customer);

internal record MaxioCustomer
{
    public long Id { get; init; }
}

internal record CreateCustomerRequest(CreateCustomer Customer);

internal record CreateCustomer
{
    public required string FirstName { get; init; }
    public required string LastName { get; init; }
    public required string Email { get; init; }
    public required string Reference { get; init; }
}

internal record SubscriptionResponse(MaxioSubscription Subscription);

internal record MaxioSubscription
{
    public long Id { get; init; }
    public string? State { get; init; }
    public string? Reference { get; init; }
    public long? ProductPriceInCents { get; init; }
    public string? Currency { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public bool? CancelAtEndOfPeriod { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>Null for subscriptions built purely from components.</summary>
    public MaxioProduct? Product { get; init; }
}

internal record CreateSubscriptionRequest(CreateSubscription Subscription);

internal record CreateSubscription
{
    public required string ProductHandle { get; init; }
    public required long CustomerId { get; init; }
    public required string Reference { get; init; }
    public required string PaymentCollectionMethod { get; init; }
}
