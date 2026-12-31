using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// Wire shapes of the parts of the Maxio API this integration uses. Serialized in snake_case.

internal sealed record ProductEnvelope(ProductPayload? Product);

internal sealed record ProductPayload(
    string? Name,
    string? Handle,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal sealed record CustomerEnvelope(CustomerPayload? Customer);

internal sealed record CustomerPayload(long Id, string? Reference);

internal sealed record SubscriptionEnvelope(SubscriptionPayload? Subscription);

internal sealed record SubscriptionPayload(
    long Id,
    string? State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    long? BalanceInCents,
    string? PaymentCollectionMethod,
    bool? CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    ProductPayload? Product,
    CustomerPayload? Customer);

internal sealed record CreateCustomerBody(NewCustomer Customer);

internal sealed record NewCustomer(string FirstName, string LastName, string Email, string Reference);

internal sealed record CreateSubscriptionBody(NewSubscription Subscription);

internal sealed record NewSubscription(
    string ProductHandle,
    long CustomerId,
    string Reference,
    string PaymentCollectionMethod);
