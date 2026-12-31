using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// The parts of Maxio's payloads we use. Property names are snake_cased by MaxioClient's serializer options.

internal record MaxioSiteEnvelope(MaxioSite Site);

internal record MaxioSite(string? Currency);

internal record MaxioProductEnvelope(MaxioProduct Product);

internal record MaxioProduct(
    string? Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    long? InitialChargeInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    long? TrialPriceInCents,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record MaxioCustomerEnvelope(MaxioCustomer Customer);

internal record MaxioCustomer(long Id, string? Reference);

internal record MaxioSubscriptionEnvelope(MaxioSubscription Subscription);

internal record MaxioSubscription(
    long Id,
    string State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CanceledAt,
    bool? CancelAtEndOfPeriod,
    MaxioProduct? Product);

internal record MaxioCreateCustomerRequest(MaxioNewCustomer Customer, string UniquenessToken);

internal record MaxioNewCustomer(string FirstName, string LastName, string Email, string Reference);

internal record MaxioCreateSubscriptionRequest(MaxioNewSubscription Subscription, string UniquenessToken);

internal record MaxioNewSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);
