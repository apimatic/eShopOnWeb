using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// The subset of the Maxio Advanced Billing wire format this application uses.
// Serialized with snake_case naming.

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

internal record MaxioCustomer(long Id, string? Reference);

internal record CreateCustomerEnvelope(CreateMaxioCustomer Customer);

internal record CreateMaxioCustomer(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionEnvelope(MaxioSubscription Subscription);

internal record MaxioSubscription(
    long Id,
    string? State,
    string? Reference,
    string? Currency,
    long? ProductPriceInCents,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    MaxioProduct? Product,
    MaxioCustomer? Customer);

internal record CreateSubscriptionEnvelope(CreateMaxioSubscription Subscription);

internal record CreateMaxioSubscription(
    string ProductHandle,
    long CustomerId,
    string Reference,
    string PaymentCollectionMethod);
