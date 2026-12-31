using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of the Maxio Advanced Billing JSON this application reads and writes, in snake_case on the
// wire. See https://developers.maxio.com/http (Customers, Subscriptions, Product Families).

internal record ProductEnvelope(Product? Product);

internal record Product(
    string? Handle,
    string? Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    long? InitialChargeInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt,
    ProductFamily? ProductFamily);

internal record ProductFamily(string? Handle);

internal record CustomerEnvelope(Customer? Customer);

internal record Customer(long Id, string? Reference);

internal record SubscriptionEnvelope(Subscription? Subscription);

internal record Subscription(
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
    Product? Product);

internal record CreateCustomerRequest(CreateCustomer Customer);

internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record CreateSubscriptionRequest(CreateSubscription Subscription);

internal record CreateSubscription(
    string ProductHandle,
    string CustomerReference,
    string Reference,
    string PaymentCollectionMethod);
