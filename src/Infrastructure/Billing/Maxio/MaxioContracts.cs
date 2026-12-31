using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// Wire shapes of the parts of the Maxio Billing API we use. Property names are serialized in snake_case.

internal sealed record ProductEnvelope(ProductContract? Product);

internal sealed record ProductContract(
    string? Handle,
    string? Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal sealed record CustomerEnvelope(CustomerContract? Customer);

internal sealed record CustomerContract(long Id);

internal sealed record CreateCustomerEnvelope(CreateCustomerContract Customer);

internal sealed record CreateCustomerContract(string FirstName, string LastName, string Email, string Reference);

internal sealed record SubscriptionEnvelope(SubscriptionContract? Subscription);

internal sealed record SubscriptionContract(
    long Id,
    string? Reference,
    string? State,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    string? PaymentCollectionMethod,
    ProductContract? Product);

internal sealed record CreateSubscriptionEnvelope(CreateSubscriptionContract Subscription);

internal sealed record CreateSubscriptionContract(
    string ProductHandle,
    long CustomerId,
    string Reference,
    string? PaymentCollectionMethod);
