using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// Wire format of the Maxio Advanced Billing API (https://developers.maxio.com). Only the fields in use are declared.
// Property names are converted to snake_case by the serializer.

internal sealed record SiteEnvelope(MaxioSite Site);

internal sealed record MaxioSite(string Currency);

internal sealed record ProductEnvelope(MaxioProduct Product);

internal sealed record MaxioProduct
{
    public string? Name { get; init; }
    public string? Handle { get; init; }
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public int Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public long? InitialChargeInCents { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public bool RequireCreditCard { get; init; }
    public DateTimeOffset? ArchivedAt { get; init; }
}

internal sealed record CustomerEnvelope(MaxioCustomer Customer);

internal sealed record MaxioCustomer(long Id, string? Reference);

internal sealed record CreateCustomerRequest(CreateCustomer Customer);

internal sealed record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal sealed record SubscriptionEnvelope(MaxioSubscription Subscription);

internal sealed record MaxioSubscription
{
    public long Id { get; init; }
    public string? State { get; init; }
    public string? Reference { get; init; }
    public long? ProductPriceInCents { get; init; }
    public long? BalanceInCents { get; init; }
    public string? Currency { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public bool? CancelAtEndOfPeriod { get; init; }
    public string? PaymentCollectionMethod { get; init; }
    public MaxioCustomer? Customer { get; init; }

    // Null for subscriptions built only from components.
    public MaxioProduct? Product { get; init; }
}

internal sealed record CreateSubscriptionRequest(CreateSubscription Subscription);

internal sealed record CreateSubscription(string ProductHandle, long CustomerId, string Reference,
    string PaymentCollectionMethod);
