using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of the Advanced Billing API contract this integration uses. Property names are
// mapped to snake_case by the gateway's serializer options.

internal sealed record SiteEnvelope(MaxioSite? Site);

internal sealed record MaxioSite(string? Currency);

internal sealed record ProductEnvelope(MaxioProduct? Product);

internal sealed record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal sealed record CustomerEnvelope(MaxioCustomer? Customer);

internal sealed record MaxioCustomer(long Id, string? Reference);

internal sealed record CreateCustomerRequest(CreateCustomer Customer);

internal sealed record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal sealed record SubscriptionEnvelope(MaxioSubscription? Subscription);

internal sealed record MaxioSubscription(
    long Id,
    string? State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    string? PaymentCollectionMethod,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CanceledAt,
    bool? CancelAtEndOfPeriod,
    MaxioProduct? Product,
    MaxioCustomer? Customer);

internal sealed record CreateSubscriptionRequest(CreateSubscription Subscription);

internal sealed record CreateSubscription(
    string ProductHandle,
    long CustomerId,
    string PaymentCollectionMethod,
    string Reference);
