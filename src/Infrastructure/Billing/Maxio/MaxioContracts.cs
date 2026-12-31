using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of Maxio's JSON this application uses. Property names are mapped to snake_case by the
// client's serializer options. Maxio wraps every resource in an object named after its type.

internal record ProductEnvelope(ProductResource Product);

internal record ProductResource(
    string? Name,
    string? Handle,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    DateTimeOffset? ArchivedAt);

internal record SiteEnvelope(SiteResource Site);

internal record SiteResource(string? Currency);

internal record CustomerEnvelope(CustomerResource Customer);

internal record CustomerResource(long Id, string? Reference);

internal record CreateCustomerRequest(CreateCustomerBody Customer);

internal record CreateCustomerBody(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionEnvelope(SubscriptionResource Subscription);

internal record SubscriptionResource(
    long Id,
    string State,
    string? Reference,
    long ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    ProductResource? Product);

internal record CreateSubscriptionRequest(CreateSubscriptionBody Subscription);

internal record CreateSubscriptionBody(
    long CustomerId,
    string ProductHandle,
    string Reference,
    string PaymentCollectionMethod);
