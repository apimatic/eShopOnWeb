using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// The subset of the Maxio wire format this integration reads and writes.
// Property names are converted to snake_case by the serializer options.

internal record ProductEnvelope(ProductContract Product);

internal record ProductContract(
    string? Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt,
    ProductFamilyContract? ProductFamily);

internal record ProductFamilyContract(string? Handle);

internal record CustomerEnvelope(CustomerContract Customer);

internal record CustomerContract(long Id, string? Reference);

internal record CreateCustomerEnvelope(CreateCustomerContract Customer);

internal record CreateCustomerContract(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionEnvelope(SubscriptionContract Subscription);

internal record SubscriptionContract(
    long Id,
    string? Reference,
    string State,
    long ProductPriceInCents,
    string Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    string? PaymentCollectionMethod,
    ProductContract? Product);

internal record CreateSubscriptionEnvelope(CreateSubscriptionContract Subscription);

internal record CreateSubscriptionContract(
    string ProductHandle,
    long CustomerId,
    string Reference,
    string PaymentCollectionMethod);
