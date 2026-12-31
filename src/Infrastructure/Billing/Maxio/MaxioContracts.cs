using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of Maxio's JSON contracts this integration uses. Property names map to snake_case.

internal record MaxioSiteEnvelope(MaxioSite Site);

internal record MaxioSite(string Currency);

internal record MaxioProductEnvelope(MaxioProduct Product);

internal record MaxioProduct(
    string? Name,
    string? Handle,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    long? InitialChargeInCents,
    long? TrialPriceInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record MaxioCustomerEnvelope(MaxioCustomer Customer);

internal record MaxioCustomer(long Id, string? Reference);

internal record MaxioCreateCustomerRequest(MaxioNewCustomer Customer);

internal record MaxioNewCustomer(string FirstName, string LastName, string Email, string Reference);

internal record MaxioSubscriptionEnvelope(MaxioSubscription Subscription);

internal record MaxioSubscription(
    long Id,
    string State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool? CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt,
    MaxioProduct? Product);

internal record MaxioCreateSubscriptionRequest(MaxioNewSubscription Subscription);

internal record MaxioNewSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);
