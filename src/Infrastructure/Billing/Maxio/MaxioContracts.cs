using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The parts of Maxio's JSON this integration uses. Names map to snake_case on the wire.
// See https://developers.maxio.com/http/advanced-billing-api.

internal record ProductEnvelope(MaxioProduct Product);

internal record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record CustomerEnvelope(MaxioCustomer Customer);

internal record MaxioCustomer(long Id);

internal record CreateCustomerRequest(CreateCustomerBody Customer);

internal record CreateCustomerBody(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionEnvelope(MaxioSubscription Subscription);

internal record MaxioSubscription(
    long Id,
    string? State,
    string? Reference,
    string? Currency,
    long? ProductPriceInCents,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    bool? CancelAtEndOfPeriod,
    MaxioProduct? Product);

internal record CreateSubscriptionRequest(CreateSubscriptionBody Subscription);

internal record CreateSubscriptionBody(long CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);

internal record SiteEnvelope(MaxioSite Site);

internal record MaxioSite(string? Currency);
