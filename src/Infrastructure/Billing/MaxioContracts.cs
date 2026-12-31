using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// The subset of the Maxio Advanced Billing API's JSON that this integration uses. Properties are snake_case on the wire.
// Reference: https://developers.maxio.com/http/advanced-billing-api

internal record CustomerEnvelope(MaxioCustomer? Customer);
internal record MaxioCustomer(long Id, string? Reference);

internal record CreateCustomerEnvelope(CreateMaxioCustomer Customer);
internal record CreateMaxioCustomer(string FirstName, string LastName, string Email, string Reference);

internal record ProductEnvelope(MaxioProduct? Product);
internal record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record SubscriptionEnvelope(MaxioSubscription? Subscription);
internal record MaxioSubscription(
    long Id,
    string? State,
    string? Reference,
    string? Currency,
    long? ProductPriceInCents,
    bool? CancelAtEndOfPeriod,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CreatedAt,
    MaxioProduct? Product);

internal record CreateSubscriptionEnvelope(CreateMaxioSubscription Subscription);
internal record CreateMaxioSubscription(long CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);
