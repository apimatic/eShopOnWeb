using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// Wire format of the Maxio Advanced Billing API (https://developers.maxio.com), limited to the
// fields used here. Property names are mapped to snake_case by the serializer.

internal record ProductEnvelope(Product? Product);

internal record Product(
    string? Handle,
    string? Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool RequireCreditCard,
    long? InitialChargeInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    DateTimeOffset? ArchivedAt);

internal record CustomerEnvelope(Customer? Customer);

internal record Customer(long Id, string? Reference);

internal record CreateCustomerEnvelope(CreateCustomer Customer);

internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionEnvelope(Subscription? Subscription);

internal record Subscription(
    long Id,
    string? State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    string? PaymentCollectionMethod,
    bool? CancelAtEndOfPeriod,
    Customer? Customer,
    Product? Product);

internal record CreateSubscriptionEnvelope(CreateSubscription Subscription);

internal record CreateSubscription(
    string ProductHandle,
    long CustomerId,
    string PaymentCollectionMethod,
    string Reference);
