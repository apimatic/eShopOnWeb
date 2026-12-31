using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// The subset of the schemas in maxio-spec/maxio/components/schemas that this integration uses.
// Property names map to the spec's snake_case names through the serializer's naming policy.

internal record ProductResponse(MaxioProduct? Product);

internal record MaxioProduct
{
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
    public DateTimeOffset? ArchivedAt { get; init; }
    public bool RequireCreditCard { get; init; }
}

internal record SiteResponse(MaxioSite? Site);

internal record MaxioSite
{
    public string? Currency { get; init; }
    public bool? RelationshipInvoicingEnabled { get; init; }
}

internal record CustomerResponse(MaxioCustomer? Customer);

internal record MaxioCustomer
{
    public long Id { get; init; }
}

internal record CreateCustomerRequest(CreateCustomer Customer);

internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionResponse(MaxioSubscription? Subscription);

internal record MaxioSubscription
{
    public long Id { get; init; }
    public string? State { get; init; }
    public string? Reference { get; init; }
    public long? ProductPriceInCents { get; init; }
    public string? Currency { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public bool? CancelAtEndOfPeriod { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>Null for subscriptions built from components only.</summary>
    public MaxioProduct? Product { get; init; }
}

internal record CreateSubscriptionRequest(CreateSubscription Subscription);

internal record CreateSubscription(string ProductHandle, long CustomerId, string Reference, string? PaymentCollectionMethod);
