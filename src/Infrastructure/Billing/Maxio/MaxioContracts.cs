using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The parts of the Maxio Billing API payloads that this integration reads and writes.
// Property names map to snake_case JSON.

internal record SiteEnvelope(SiteContract? Site);

internal record SiteContract(string? Currency, bool RelationshipInvoicingEnabled);

internal record ProductEnvelope(ProductContract? Product);

internal record ProductContract(
    string? Handle,
    string? Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record CustomerEnvelope(CustomerContract? Customer);

internal record CustomerContract(long Id, string? Reference);

internal record CreateCustomerEnvelope(CreateCustomerContract Customer);

internal record CreateCustomerContract(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionEnvelope(SubscriptionContract? Subscription);

internal record SubscriptionContract(
    long Id,
    string? State,
    string? Reference,
    string? Currency,
    long ProductPriceInCents,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    ProductContract? Product);

internal record CreateSubscriptionEnvelope(CreateSubscriptionContract Subscription);

internal record CreateSubscriptionContract(
    string ProductHandle,
    long CustomerId,
    string Reference,
    string PaymentCollectionMethod);
