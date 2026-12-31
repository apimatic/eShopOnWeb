using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// The parts of the Maxio Advanced Billing API (https://developers.maxio.com) used here.
// Property names map to snake_case on the wire.

internal record ProductEnvelope(MaxioProduct Product);

internal record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record CustomerEnvelope(MaxioCustomer Customer);

internal record MaxioCustomer(long Id, string? Reference);

internal record SubscriptionEnvelope(MaxioSubscription Subscription);

internal record MaxioSubscription(
    long Id,
    string? State,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    string? PaymentCollectionMethod,
    MaxioProduct? Product);

internal record SiteEnvelope(MaxioSite Site);

internal record MaxioSite(string? Currency, bool? RelationshipInvoicingEnabled);

internal record CreateCustomerRequest(CreateCustomer Customer);

internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record CreateSubscriptionRequest(CreateSubscription Subscription, string UniquenessToken);

internal record CreateSubscription(string ProductHandle, long CustomerId, string PaymentCollectionMethod);
