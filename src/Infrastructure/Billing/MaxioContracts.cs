using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// The subset of the Maxio Advanced Billing API contract this integration uses, serialized in snake_case.
// Reference: https://developers.maxio.com/http/advanced-billing-api

internal record SiteEnvelope(MaxioSite? Site);

internal record MaxioSite(string? Currency);

internal record ProductEnvelope(MaxioProduct? Product);

internal record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    long? InitialChargeInCents,
    long? TrialPriceInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    DateTimeOffset? ArchivedAt);

internal record CustomerEnvelope(MaxioCustomer? Customer);

internal record MaxioCustomer(long Id);

internal record CreateCustomerEnvelope(CreateMaxioCustomer Customer);

internal record CreateMaxioCustomer(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionEnvelope(MaxioSubscription? Subscription);

internal record MaxioSubscription(
    long Id,
    string? State,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool? CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CanceledAt,
    MaxioProduct? Product);

internal record CreateSubscriptionEnvelope(CreateMaxioSubscription Subscription);

internal record CreateMaxioSubscription(string ProductHandle, long CustomerId, string PaymentCollectionMethod, string Reference);
