using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// Wire shapes of the parts of the Maxio Billing API that are used. Serialized as snake_case.

internal sealed record ProductEnvelope(MaxioProduct? Product);

internal sealed record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool RequireCreditCard,
    long? InitialChargeInCents,
    long? TrialPriceInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    DateTimeOffset? ArchivedAt);

internal sealed record CustomerEnvelope(MaxioCustomer? Customer);

internal sealed record MaxioCustomer(long Id, string? Reference);

internal sealed record SubscriptionEnvelope(MaxioSubscription? Subscription);

internal sealed record MaxioSubscription(
    long Id,
    string? State,
    string? Reference,
    long ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    MaxioCustomer? Customer,
    MaxioProduct? Product);

internal sealed record SiteEnvelope(MaxioSite? Site);

internal sealed record MaxioSite(string? Currency, bool RelationshipInvoicingEnabled);

internal sealed record CreateCustomerBody(CreateCustomer Customer, string UniquenessToken);

internal sealed record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal sealed record CreateSubscriptionBody(CreateSubscription Subscription, string UniquenessToken);

internal sealed record CreateSubscription(
    string ProductHandle,
    long CustomerId,
    string Reference,
    string PaymentCollectionMethod);
