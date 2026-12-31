using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of the Advanced Billing wire format this integration uses. Property names are
// serialized in snake_case. Reference: https://developers.maxio.com/http

internal sealed record ProductEnvelope(MaxioProduct? Product);

internal sealed record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal sealed record CustomerEnvelope(MaxioCustomer? Customer);

internal sealed record MaxioCustomer(long Id, string? Reference);

internal sealed record CreateCustomerEnvelope(MaxioNewCustomer Customer);

internal sealed record MaxioNewCustomer(string FirstName, string LastName, string Email, string Reference);

internal sealed record SubscriptionEnvelope(MaxioSubscription? Subscription);

internal sealed record MaxioSubscription(
    long Id,
    string? State,
    string? Reference,
    long ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CreatedAt,
    MaxioProduct? Product);

internal sealed record CreateSubscriptionEnvelope(MaxioNewSubscription Subscription);

internal sealed record MaxioNewSubscription(
    long CustomerId,
    string ProductHandle,
    string Reference,
    string PaymentCollectionMethod);
