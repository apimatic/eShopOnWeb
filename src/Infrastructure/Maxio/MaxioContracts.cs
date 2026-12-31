using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// The parts of Maxio's JSON messages that are used here. Names map to snake_case.

internal record ProductEnvelope(MaxioProduct? Product);

internal record MaxioProduct(
    string? Name,
    string? Handle,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record SiteEnvelope(MaxioSite? Site);

internal record MaxioSite(string? Currency);

internal record CustomerEnvelope(MaxioCustomer? Customer);

internal record MaxioCustomer(long Id);

internal record SubscriptionEnvelope(MaxioSubscription? Subscription);

internal record MaxioSubscription(
    long Id,
    string? State,
    string? Currency,
    long? ProductPriceInCents,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    MaxioProduct? Product);

internal record CreateCustomerRequest(NewCustomer Customer);

internal record NewCustomer(string FirstName, string LastName, string Email, string Reference);

internal record CreateSubscriptionRequest(NewSubscription Subscription);

internal record NewSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);
