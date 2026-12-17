using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record SubscriptionDetails(
    int Id,
    string? Reference,
    int CustomerId,
    int PlanId,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    decimal Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CanceledAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? TrialStartedAt,
    DateTimeOffset? TrialEndedAt,
    bool? CancelAtEndOfPeriod,
    string? PaymentCollectionMethod,
    int? ProductPricePointId);
