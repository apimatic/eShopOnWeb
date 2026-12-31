using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The parts of the Maxio request and response bodies this integration uses. Serialized with
// snake_case names; unknown response fields are ignored.

internal record ProductEnvelope(MaxioProduct? Product);

internal record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record CustomerEnvelope(MaxioCustomer? Customer);

internal record MaxioCustomer(long Id, string? Reference);

internal record SubscriptionEnvelope(MaxioSubscription? Subscription);

internal record MaxioSubscription(
    long Id,
    string? Reference,
    string? State,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CanceledAt,
    bool? CancelAtEndOfPeriod,
    string? PaymentCollectionMethod,
    MaxioProduct? Product);

internal record CreateCustomerRequest(CreateCustomerBody Customer, string UniquenessToken);

internal record CreateCustomerBody(string FirstName, string LastName, string Email, string Reference);

internal record CreateSubscriptionRequest(CreateSubscriptionBody Subscription, string UniquenessToken);

internal record CreateSubscriptionBody(
    string ProductHandle,
    long CustomerId,
    string Reference,
    string PaymentCollectionMethod);
